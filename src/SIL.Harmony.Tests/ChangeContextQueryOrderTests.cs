using Microsoft.Extensions.Logging.Abstractions;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Mocks;

namespace SIL.Harmony.Tests;

/// <summary>
/// A change that loops over a context query has to see the same order on every client, whichever entities came from
/// the checkpoint and whichever from the commits being replayed.
/// </summary>
public class ChangeContextQueryOrderTests : CommitTestBase
{
    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    private static readonly Guid Target = Id(9);

    /// <summary>records what the context queries return while it applies</summary>
    private class RecordQueriesChange(Guid entityId) : EditChange<Word>(entityId)
    {
        public List<Guid> Referencing { get; } = [];
        public List<Guid> OfType { get; } = [];

        public override async ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            await foreach (var word in context.GetObjectsReferencing(entity.Id).OfType<Word>()) Referencing.Add(word.Id);
            await foreach (var word in context.GetObjectsOfType<Word>(nameof(Word))) OfType.Add(word.Id);
        }
    }

    private static Word Referrer(int id) => new() { Id = Id(id), Text = $"word {id}", AntonymId = Target };

    [Fact]
    public async Task QueriesReturnEntitiesOrderedByIdAcrossTheBaselineAndTheReplay()
    {
        //ids interleave: the baseline holds 5, 1 and 3; the replay creates 4 and 2, and edits 3
        var baselineCommit = NextCommit();
        var baseline = new FakeSnapshotView([.. new IObjectBase[] { new Word { Id = Target, Text = "target" }, Referrer(5), Referrer(1), Referrer(3) }
            .Select(e => new ObjectSnapshot(e, baselineCommit, isRoot: true))]);
        var record = new RecordQueriesChange(Target);
        var commit = NextCommit(
            new NewWordChange(Id(4), "word 4", antonymId: Target),
            new NewWordChange(Id(2), "word 2", antonymId: Target),
            SetWord(Id(3), "word 3 edited"),
            record);

        await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(baseline, [commit], SampleConfig, NullLogger.Instance);

        record.Referencing.Should().Equal(Id(1), Id(2), Id(3), Id(4), Id(5));
        record.OfType.Should().Equal(Id(1), Id(2), Id(3), Id(4), Id(5), Target);
    }
}
