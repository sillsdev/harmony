using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Db;
using SIL.Harmony.Sample;

namespace SIL.Harmony.Tests.Db;

/// <summary>
/// Timing tests can't see a full table scan until the history is far bigger than a test can afford to seed,
/// so these check the query plans instead. SQLite picks the same plan at any size while a database has no ANALYZE statistics.
/// </summary>
public class WriteQueryPlanTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public async Task Writing_DoesNotScanTheHistory(int entityCount, bool withProjectedEntityInterceptor)
    {
        var plans = new QueryPlanRecorder();
        await using var dataModelTest = new DataModelTestBase(configure: services =>
        {
            services.ConfigureDbContext<SampleDbContext>(builder => builder.AddInterceptors(plans));
            if (withProjectedEntityInterceptor) services.AddScoped<IProjectedEntityInterceptor, NoOpInterceptor>();
        });
        var wordIds = Enumerable.Range(0, entityCount).Select(_ => Guid.NewGuid()).ToArray();
        //the first write has no checkpoint to resume from, so it loads the whole (empty) history, which is a scan
        await dataModelTest.WriteNextChange(wordIds.Select(id => dataModelTest.SetWord(id, "first")));
        plans.Steps.Clear();

        await dataModelTest.WriteNextChange(wordIds.Select(id => dataModelTest.SetWord(id, "second")));

        plans.Steps.Should().Contain(step => step.Sql.Contains("json_each"), "the write should prefetch");
        ShouldReadSnapshotsByIndexWheneverScanningS(plans);
        plans.Steps.Where(step => step.Plan.StartsWith("SCAN", StringComparison.Ordinal))
            .Select(step => step.Plan).Distinct()
            .Should().BeSubsetOf([
                //the prefetched rows, and the json_each over the id list
                "SCAN s",
                "SCAN json_each VIRTUAL TABLE INDEX 1:",
                "SCAN CONSTANT ROW",
            ]);
    }

    [Fact]
    public async Task DeletingAReferencedEntity_DoesNotGroupTheWholeHistory()
    {
        var plans = new QueryPlanRecorder();
        await using var dataModelTest = new DataModelTestBase(configure: services =>
            services.ConfigureDbContext<SampleDbContext>(builder => builder.AddInterceptors(plans)));
        var wordId = Guid.NewGuid();
        await dataModelTest.WriteNextChange(dataModelTest.SetWord(wordId, "word"));
        await dataModelTest.WriteNextChange(dataModelTest.NewDefinition(wordId, "definition", "noun"));
        plans.Steps.Clear();

        await dataModelTest.WriteNextChange(dataModelTest.DeleteWord(wordId));

        plans.Steps.Should().Contain(step => step.Sql.Contains("instr(\"References\""), "the delete should look up what references the word");
        ShouldReadSnapshotsByIndexWheneverScanningS(plans);
        //scanning the references index for the id is the point; scanning the table or grouping every entity's history is what this guards against
        plans.Steps.Where(step => step.Plan.StartsWith("SCAN", StringComparison.Ordinal))
            .Select(step => step.Plan).Distinct()
            .Should().BeSubsetOf([
                "SCAN Snapshots USING COVERING INDEX IX_Snapshots_References_EntityId",
                "SCAN s",
                "SCAN r VIRTUAL TABLE INDEX 1:",
                "SCAN json_each VIRTUAL TABLE INDEX 1:",
                "SCAN CONSTANT ROW",
                //the json arrays of each newest snapshot's references and of the looked up ids
                "SCAN r EXISTS VIRTUAL TABLE INDEX 1:",
                "SCAN i VIRTUAL TABLE INDEX 1:",
            ]);
    }

    [Fact]
    public async Task RewindingWithAnInterceptor_DoesNotGroupTheWholeHistory()
    {
        var plans = new QueryPlanRecorder();
        await using var dataModelTest = new DataModelTestBase(configure: services =>
        {
            services.ConfigureDbContext<SampleDbContext>(builder => builder.AddInterceptors(plans));
            services.AddScoped<IProjectedEntityInterceptor, NoOpInterceptor>();
        });
        var wordId = Guid.NewGuid();
        var first = await dataModelTest.WriteNextChange(dataModelTest.SetWord(wordId, "first"));
        var latest = await dataModelTest.WriteChangeAt(first.DateTime.AddHours(2), dataModelTest.SetWord(wordId, "latest"));
        plans.Steps.Clear();

        await dataModelTest.WriteChangeBefore(latest, dataModelTest.SetWord(wordId, "between"));

        plans.Steps.Should().Contain(step => step.Sql.Contains("json_each"), "the rewound entities' current snapshots should be read by id");
        ShouldReadSnapshotsByIndexWheneverScanningS(plans);
        plans.Steps.Where(step => step.Plan.StartsWith("SCAN", StringComparison.Ordinal))
            .Select(step => step.Plan).Distinct()
            .Should().BeSubsetOf([
                "SCAN s",
                "SCAN json_each VIRTUAL TABLE INDEX 1:",
                "SCAN CONSTANT ROW",
            ]);
    }

    private sealed class NoOpInterceptor : IProjectedEntityInterceptor
    {
        public ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch) => ValueTask.CompletedTask;
    }

    /// <summary>"SCAN s" could be the candidate rows or the whole snapshots table, so every command with one has to read the table by index</summary>
    private static void ShouldReadSnapshotsByIndexWheneverScanningS(QueryPlanRecorder plans)
    {
        plans.Steps.GroupBy(step => step.Sql)
            .Where(command => command.Any(step => step.Plan == "SCAN s"))
            .Should().AllSatisfy(command => command.Select(step => step.Plan)
                .Should().Contain("SEARCH s USING INDEX IX_Snapshots_EntityId (EntityId=?)"));
    }

    private sealed record PlanStep(string Plan, string Sql);

    private sealed class QueryPlanRecorder : DbCommandInterceptor
    {
        public List<PlanStep> Steps { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Explain(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Explain(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Explain(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Explain(command);
            return ValueTask.FromResult(result);
        }

        private void Explain(DbCommand command)
        {
            using var explain = command.Connection!.CreateCommand();
            explain.Transaction = command.Transaction;
            explain.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
            foreach (DbParameter parameter in command.Parameters)
            {
                var copy = explain.CreateParameter();
                copy.ParameterName = parameter.ParameterName;
                copy.Value = parameter.Value;
                explain.Parameters.Add(copy);
            }

            using var reader = explain.ExecuteReader();
            while (reader.Read()) Steps.Add(new PlanStep(reader.GetString(3), command.CommandText));
        }
    }
}
