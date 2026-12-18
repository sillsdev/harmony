using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Sample;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.Db;

public class ReferrerLookupTests : DataModelTestBase
{
    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    public async Task ExpectedLookups_FindTheSameReferrersAsSingleLookups(int expectedCount)
    {
        var oldAntonym = Guid.NewGuid();
        var newAntonym = Guid.NewGuid();
        var wordId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var deletedDefinitionId = Guid.NewGuid();
        await WriteNextChange(SetWord(oldAntonym, "hot"));
        await WriteNextChange(SetWord(newAntonym, "warm"));
        await WriteNextChange(SetWord(wordId, "cold"));
        await WriteNextChange(new SetAntonymReferenceChange(wordId, oldAntonym));
        await WriteNextChange(new SetAntonymReferenceChange(wordId, newAntonym));
        await WriteNextChange(NewDefinition(wordId, "definition", "noun", definitionId: definitionId));
        await WriteNextChange(NewDefinition(wordId, "deleted", "noun", definitionId: deletedDefinitionId));
        await WriteNextChange(new DeleteChange<Definition>(deletedDefinitionId));
        //up to 6 ids are matched as text, more through json_each
        Guid[] ids = [wordId, definitionId, oldAntonym, newAntonym, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

        await using var repo = CreateRepository();
        var batched = repo.CurrentSnapshotView();
        batched.ExpectReferenceLookups(ids.Take(expectedCount));
        foreach (var id in ids)
        {
            foreach (var includeDeleted in new[] { true, false })
            {
                var single = await repo.CurrentSnapshotView().WhereReferences(id, includeDeleted)
                    .Select(s => s.EntityId).ToArrayAsync(TestContext.Current.CancellationToken);
                (await batched.WhereReferences(id, includeDeleted).Select(s => s.EntityId)
                        .ToArrayAsync(TestContext.Current.CancellationToken))
                    .Should().BeEquivalentTo(single, $"referrers of {id}, includeDeleted: {includeDeleted}");
            }
        }

        //guards the test: the batched query must find the ids as the single text match does
        (await batched.WhereReferences(wordId, includeDeleted: true).Select(s => s.EntityId)
                .ToArrayAsync(TestContext.Current.CancellationToken))
            .Should().BeEquivalentTo([definitionId, deletedDefinitionId]);
    }

    [Fact]
    public async Task DeletingManyInOneCommit_MatchesRegeneration()
    {
        var words = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var definitions = words.Select(_ => Guid.NewGuid()).ToArray();
        var holder = Guid.NewGuid();
        for (var i = 0; i < words.Length; i++)
        {
            await WriteNextChange(SetWord(words[i], $"word {i}"));
            await WriteNextChange(NewDefinition(words[i], $"definition {i}", "noun", definitionId: definitions[i]));
            await WriteNextChange(NewExampleChange.FromString(definitions[i], $"example {i}"));
        }
        await WriteNextChange(SetWord(holder, "holder"));
        await WriteNextChange(new SetAntonymReferenceChange(holder, words[0]));

        await WriteNextChange([
            //the holder moves off words[0] in this commit, so deleting words[0] must leave it alone
            new SetAntonymReferenceChange(holder, words[3]),
            DeleteWord(words[0]),
            DeleteWord(words[1]),
            new DeleteChange<Definition>(definitions[1]),
            new DeleteChange<Definition>(definitions[2]),
            DeleteWord(words[3]),
        ]);
        var incremental = await CurrentState();

        await DataModel.RegenerateSnapshots();

        (await CurrentState()).Should().BeEquivalentTo(incremental);
        incremental.Single(s => s.EntityId == holder).References.Should().BeEmpty();
        incremental.Count(s => s.EntityIsDeleted).Should().Be(11, "words 0, 1 and 3, and all four definitions and their examples");
    }

    [Fact]
    public async Task DeletingAWordAndItsDefinitionsInOneCommit_BatchesReferrerLookups()
    {
        var counter = new ReferrerQueryCounter();
        await using var model = new DataModelTestBase(configure: services =>
            services.ConfigureDbContext<SampleDbContext>(builder => builder.AddInterceptors(counter)));
        var wordId = Guid.NewGuid();
        Guid[] definitionIds = [Guid.NewGuid(), Guid.NewGuid()];
        await model.WriteNextChange(model.SetWord(wordId, "word"));
        foreach (var definitionId in definitionIds)
        {
            await model.WriteNextChange(model.NewDefinition(wordId, "definition", "noun", definitionId: definitionId));
            await model.WriteNextChange(NewExampleChange.FromString(definitionId, "example"));
        }
        counter.Count = 0;

        await model.WriteNextChange([model.DeleteWord(wordId), .. definitionIds.Select(id => new DeleteChange<Definition>(id))]);

        //one lookup per deleted entity would be 5: the word, two definitions, two examples
        counter.Count.Should().Be(2, "the word and its definitions in one query, then both examples the cascade finds");
    }

    [Fact]
    public async Task AFailedLookup_IsNotCachedAsHavingNoReferrers()
    {
        var counter = new ReferrerQueryCounter();
        await using var model = new DataModelTestBase(configure: services =>
            services.ConfigureDbContext<SampleDbContext>(builder => builder.AddInterceptors(counter)));
        var wordId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        await model.WriteNextChange(model.SetWord(wordId, "word"));
        await model.WriteNextChange(model.NewDefinition(wordId, "definition", "noun", definitionId: definitionId));
        await using var repo = model.CreateRepository();
        var view = repo.CurrentSnapshotView();

        counter.FailNext = true;
        var lookup = () => view.WhereReferences(wordId, includeDeleted: true).ToArrayAsync(TestContext.Current.CancellationToken).AsTask();
        await lookup.Should().ThrowAsync<InvalidOperationException>();

        (await view.WhereReferences(wordId, includeDeleted: true).Select(s => s.EntityId)
                .ToArrayAsync(TestContext.Current.CancellationToken))
            .Should().Equal(definitionId);
    }

    [Fact]
    public async Task ALookupOutsideADelete_DoesNotAddItsReferrersToTheNextLookup()
    {
        var counter = new ReferrerQueryCounter();
        await using var model = new DataModelTestBase(configure: services =>
            services.ConfigureDbContext<SampleDbContext>(builder => builder.AddInterceptors(counter)));
        var wordId = Guid.NewGuid();
        var otherWordId = Guid.NewGuid();
        await model.WriteNextChange(model.SetWord(wordId, "word"));
        await model.WriteNextChange(model.SetWord(otherWordId, "other"));
        await model.WriteNextChange(model.NewDefinition(wordId, "definition", "noun"));
        await using var repo = model.CreateRepository();
        var view = repo.CurrentSnapshotView();

        await view.WhereReferences(wordId, includeDeleted: true).ToArrayAsync(TestContext.Current.CancellationToken);
        await view.WhereReferences(otherWordId, includeDeleted: true).ToArrayAsync(TestContext.Current.CancellationToken);

        counter.LastCommandText.Should().NotContain("json_extract").And.NotContain("json_each(\"rs\"");
    }

    private async Task<SnapshotState[]> CurrentState()
    {
        await using var repo = CreateRepository();
        return await repo.CurrentSnapshotView().All()
            .Select(s => new SnapshotState(s.EntityId, s.EntityIsDeleted, [.. s.References.Order()]))
            .ToArrayAsync(TestContext.Current.CancellationToken);
    }

    private sealed record SnapshotState(Guid EntityId, bool EntityIsDeleted, Guid[] References);

    private sealed class ReferrerQueryCounter : DbCommandInterceptor
    {
        public int Count { get; set; }
        public string LastCommandText { get; private set; } = "";
        public bool FailNext { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("\"References\" <> '[]'")) return ValueTask.FromResult(result);
            Count++;
            LastCommandText = command.CommandText;
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("simulated failure");
            }
            return ValueTask.FromResult(result);
        }
    }
}
