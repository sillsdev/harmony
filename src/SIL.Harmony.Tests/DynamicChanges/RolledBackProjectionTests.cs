using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// A commit that arrives late rolls the snapshots back to a checkpoint and replays. An entity the first replay changed
/// and the second one doesn't gets no new snapshot, so its projected row has to be put back from what is left.
/// </summary>
public class RolledBackProjectionTests : DataModelTestBase
{
    private sealed class RecordingInterceptor : IProjectedEntityInterceptor
    {
        public List<(Guid Id, ProjectedChangeKind Kind, string? Note)[]> Batches { get; } = [];

        public ValueTask OnProjectedEntitiesChanged(ProjectedEntityBatch batch)
        {
            Batches.Add([.. batch.Changes.Select(c => (c.EntityId, c.Kind, (c.Entity as Word)?.Note))]);
            return ValueTask.CompletedTask;
        }
    }

    private static readonly RecordingInterceptor Interceptor = new();

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _c = Guid.NewGuid();
    private Commit _noteSet = null!;

    public RolledBackProjectionTests() : base(configure: services =>
    {
        services.AddScoped<IProjectedEntityInterceptor>(_ => Interceptor);
        TestChanges.Register(services);
    })
    {
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(SetWord(_a, "a"));
        await WriteNextChange(SetWord(_b, "b"));
        await WriteNextChange(SetWord(_c, "c"));
        _noteSet = await WriteNextChange(SetWordNote(_a, "the note"));
    }

    private async Task<Word?> ProjectedWord(Guid id) =>
        await DbContext.Set<Word>().AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, TestContext.Current.CancellationToken);

    private async Task<Definition?> ProjectedDefinition(Guid id) =>
        await DbContext.Set<Definition>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, TestContext.Current.CancellationToken);

    /// <summary>a move of the note that sorts before every other move, and arrives after them</summary>
    private Task LateMoveToB() => AddCommitsViaSync([CommitAt(_noteSet.DateTime.AddHours(1), new MoveNoteChange(_a, _b))]);

    [Fact]
    public async Task AnEntityTheReplayStopsChangingGetsItsProjectedRowBack()
    {
        await WriteNextChange(new MoveNoteChange(_a, _c));
        (await ProjectedWord(_c))!.Note.Should().Be("the note");

        await LateMoveToB();

        (await DataModel.GetLatest<Word>(_c))!.Note.Should().BeNull();
        (await ProjectedWord(_c))!.Note.Should().BeNull("the move to b took the note first, so the move to c found none");
        (await ProjectedWord(_b))!.Note.Should().Be("the note");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEntityTheReplayNoLongerCreatesLosesItsProjectedRow()
    {
        var created = Guid.NewGuid();
        await WriteNextChange(new MoveNoteChange(_a, created, createTarget: true));
        (await ProjectedWord(created))!.Text.Should().Be("the note");

        await LateMoveToB();

        (await DataModel.GetLatest<Word>(created)).Should().BeNull();
        (await ProjectedWord(created)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ARowUnderAParentTheReplayNoLongerCreatesKeepsItsChildren()
    {
        var created = Guid.NewGuid();
        var definition = Guid.NewGuid();
        var example = Guid.NewGuid();
        await WriteNextChange(NewDefinition(_c, "a definition", "noun", definitionId: definition));
        await WriteNextChange(NewExampleChange.FromString(definition, "an example", example));
        _noteSet = await WriteNextChange(SetWordNote(_a, "another note"));
        //the definition moves to a word this change creates, and its row follows. The replay then removes that word's
        //row, which would take the definition's row and the example's with it (ON DELETE CASCADE)
        await WriteNextChange(new MoveNoteChange(_a, created, createTarget: true, adoptDefinitionId: definition));
        (await ProjectedDefinition(definition))!.WordId.Should().Be(created);

        await LateMoveToB();

        (await ProjectedWord(created)).Should().BeNull();
        (await ProjectedDefinition(definition))!.WordId.Should().Be(_c);
        (await DbContext.Set<Example>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == example, TestContext.Current.CancellationToken))
            .Should().NotBeNull("the replay never touched the example, so nothing would write its row again");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEntityTheReplayNoLongerRevivesLosesItsProjectedRow()
    {
        await WriteNextChange(DeleteWord(_c));
        await WriteNextChange(new MoveNoteChange(_a, _c, createTarget: true));
        (await ProjectedWord(_c))!.Text.Should().Be("the note");

        await LateMoveToB();

        (await DataModel.GetLatest<Word>(_c))!.DeletedAt.Should().NotBeNull();
        (await ProjectedWord(_c)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task RestoredAndRemovedRowsAreReportedWithTheRestOfTheBatch()
    {
        var created = Guid.NewGuid();
        await WriteNextChange(new MoveNoteChange(_a, _c));
        await WriteNextChange(new SetWordNoteChange(_a, "second note"));
        await WriteNextChange(new MoveNoteChange(_a, created, createTarget: true));
        Interceptor.Batches.Clear();

        //takes both notes: the first move leaves a without one, and the second note is set after this
        await AddCommitsViaSync([
            CommitAt(_noteSet.DateTime.AddHours(1), new MoveNoteChange(_a, _b)),
            CommitAt(_noteSet.DateTime.AddDays(2).AddHours(1), new MoveNoteChange(_a, _b)),
        ]);

        Interceptor.Batches.Should().ContainSingle().Which.Should().BeEquivalentTo([
            (_a, ProjectedChangeKind.Upsert, (string?)null),
            (_b, ProjectedChangeKind.Upsert, "second note"),
            (_c, ProjectedChangeKind.Upsert, (string?)null),
            (created, ProjectedChangeKind.Delete, (string?)null),
        ]);
        await this.AssertMatchesRegeneration();
    }
}
