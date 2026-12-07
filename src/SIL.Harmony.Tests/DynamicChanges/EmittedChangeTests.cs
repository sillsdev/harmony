using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SIL.Harmony.Changes;
using SIL.Harmony.Config;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;
using SIL.Harmony.Tests.Mocks;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// A change can emit changes while it applies. Replay applies them under the same commit, and no commit ever stores
/// them, so every test ends by checking that a replay of the whole history derives the same state.
/// </summary>
public class EmittedChangeTests : DataModelTestBase
{
    private static readonly RecordingLoggerProvider Logs = new();

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _log = Guid.NewGuid();

    public EmittedChangeTests() : base(configure: services =>
    {
        services.AddLogging(logging => logging.AddProvider(Logs));
        TestChanges.Register(services);
    })
    {
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await WriteNextChange(SetWord(_a, "a"));
        await WriteNextChange(SetWord(_b, "b"));
        await WriteNextChange(SetWord(_log, "log"));
    }

    private async Task<Word> Word(Guid id) => (await DataModel.GetLatest<Word>(id))!;

    private async Task<string?> Note(Guid id) => (await Word(id)).Note;

    /// <summary>a commit from another client, which this client replays instead of authoring</summary>
    private async Task<Commit> Sync(IChange change, int? authoredModelVersion = null)
    {
        var commit = BuildCommit(Guid.NewGuid(), NextDate(), [change]);
        foreach (var changeEntity in commit.ChangeEntities)
        {
            changeEntity.AuthoredModelVersion = authoredModelVersion ?? HarmonyConfig.CurrentModelVersion;
        }

        await AddCommitsViaSync([commit]);
        return commit;
    }

    [Fact]
    public async Task AnEmittedChangeAppliesUnderTheCommitThatEmittedIt()
    {
        var commit = await WriteNextChange(new CascadeChange(_a, Step.Append(_b, "from a")));

        (await Note(_b)).Should().Be("from a");
        var snapshot = await DataModel.GetLatestSnapshotByObjectId(_b);
        snapshot.CommitId.Should().Be(commit.Id);
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEmittedChangeIsNotStoredInTheCommit()
    {
        var commit = await WriteNextChange(new CascadeChange(_a, Step.Append(_b, "from a")));

        var stored = await DbContext.ChangeEntities.AsNoTracking().Where(c => c.CommitId == commit.Id)
            .ToArrayAsync(TestContext.Current.CancellationToken);
        stored.Should().ContainSingle().Which.EntityId.Should().Be(_a);
    }

    [Fact]
    public async Task EmittedChangesApplyBeforeTheNextChangeInTheCommit()
    {
        await WriteNextChange([
            new CascadeChange(_a, Step.Append(_log, "emitted,")),
            new CascadeChange(_log, "authored", []),
        ]);

        (await Note(_log)).Should().Be("emitted,authored");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task EmittedChangesApplyFirstInFirstOut()
    {
        await WriteNextChange(new CascadeChange(_a,
            Step.Append(_log, "1", Step.Append(_log, "3", Step.Append(_log, "5"))),
            Step.Append(_log, "2", Step.Append(_log, "4"))));

        (await Note(_log)).Should().Be("12345");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEmittedChangeAppliesToADeletedTarget()
    {
        await WriteNextChange(DeleteWord(_b));

        await WriteNextChange(new CascadeChange(_a, Step.Append(_b, "after delete")));

        var word = await Word(_b);
        word.Note.Should().Be("after delete");
        word.DeletedAt.Should().NotBeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEmittedEditOfAnEntityThatNeverExistedIsSkipped()
    {
        var missing = Guid.NewGuid();

        await WriteNextChange(new CascadeChange(_a, Step.Append(missing, "lost"), Step.Append(_b, "kept")));

        (await DataModel.GetLatest<Word>(missing)).Should().BeNull();
        (await Note(_b)).Should().Be("kept", "the rest of the cascade still applies");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEmittedChangeCanCreateAnEntity()
    {
        var created = Guid.NewGuid();

        await WriteNextChange(new CascadeChange(_a, Step.Create(created, "created"), Step.Append(created, "then edited")));

        var word = await Word(created);
        word.Text.Should().Be("created");
        word.Note.Should().Be("then edited", "a later change in the cascade sees the entity an earlier one created");
        (await DbContext.Set<Word>().AsNoTracking().SingleAsync(w => w.Id == created, TestContext.Current.CancellationToken))
            .Note.Should().Be("then edited");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEmittedCreateRevivesADeletedEntity()
    {
        await WriteNextChange(DeleteWord(_b));

        await WriteNextChange(new CascadeChange(_a, Step.Create(_b, "b again")));

        var word = await Word(_b);
        word.Text.Should().Be("b again");
        word.DeletedAt.Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AnEmittedDeleteCascadesToReferrers()
    {
        var definitionId = Guid.NewGuid();
        await WriteNextChange(NewDefinition(_b, "a definition", "noun", definitionId: definitionId));

        await WriteNextChange(new CascadeChange(_a, Step.Delete(_b)));

        (await Word(_b)).DeletedAt.Should().NotBeNull();
        (await DataModel.GetLatestSnapshotByObjectId(definitionId)).EntityIsDeleted.Should().BeTrue();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AuthoringAChangeThatEmitsAChangeOfTheWrongTypeThrows()
    {
        var author = async () => await WriteNextChange(new CascadeChange(_a, "edited", [Step.WrongType(_b)]));

        await author.Should().ThrowAsync<CommitValidationException>();
        (await Note(_a)).Should().BeNull("the commit was rejected");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ReplayingAnEmittedChangeOfTheWrongTypeSkipsIt()
    {
        await Sync(new CascadeChange(_a, "edited", [Step.WrongType(_b), Step.Append(_b, "kept")]));

        (await Note(_a)).Should().Be("edited");
        (await Note(_b)).Should().Be("kept", "the rest of the cascade still applies");
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ReplayingAChangeThatProducesTheWrongTypeDropsWhatItEmitted()
    {
        //a deleted word can be revived, which is the only way a change gets to produce an entity for an id in use
        await WriteNextChange(DeleteWord(_b));

        await Sync(new CascadeChange(_a, "edited",
            [Step.EmitThenCreateTag(_b, Step.Append(_a, ", leaked")), Step.Append(_a, ", kept")]));

        (await Note(_a)).Should().Be("edited, kept", "the rejected change is ignored together with what it emitted");
        (await DataModel.GetLatest<Word>(_b))!.DeletedAt.Should().NotBeNull();
        await this.AssertMatchesRegeneration();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEmittedChangeThatThrowsFailsTheCommit(bool authoredHere)
    {
        var change = new CascadeChange(_a, "edited", [Step.Append(_b, "before the throw"), Step.Throw(_b)]);

        var write = async () => await (authoredHere ? WriteNextChange(change).AsTask() : Sync(change));

        await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("this change always throws");
        (await Note(_a)).Should().BeNull();
        (await Note(_b)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task AThrowUnderAChangeFromANewerModelVersionSkipsTheWholeCascade()
    {
        var newerVersion = HarmonyConfig.CurrentModelVersion + 1;

        var commit = await Sync(new CascadeChange(_a, "edited", [Step.Append(_b, "before the throw"), Step.Throw(_b)]), newerVersion);
        await Sync(new CascadeChange(_log, "next commit", []));

        (await Note(_a)).Should().BeNull("the authored change is skipped with everything it caused");
        (await Note(_b)).Should().BeNull();
        (await Note(_log)).Should().Be("next commit");
        (await DbContext.Snapshots.AsNoTracking().CountAsync(s => s.CommitId == commit.Id, TestContext.Current.CancellationToken))
            .Should().Be(0);
        Logs.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(commit.Id.ToString()));
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ASkippedCascadeLeavesTheRestOfItsCommitAlone()
    {
        var newerVersion = HarmonyConfig.CurrentModelVersion + 1;
        var commit = BuildCommit(Guid.NewGuid(), NextDate(), [
            new CascadeChange(_log, "first,", []),
            new CascadeChange(_a, "edited", [Step.Append(_log, "lost,"), Step.Throw(_b)]),
            new CascadeChange(_log, "last", []),
        ]);
        foreach (var changeEntity in commit.ChangeEntities) changeEntity.AuthoredModelVersion = newerVersion;

        await AddCommitsViaSync([commit]);

        (await Note(_log)).Should().Be("first,last");
        (await Note(_a)).Should().BeNull();
        await this.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task ACommitThatEmitsAndArrivesLateDerivesTheSameState()
    {
        var first = await WriteNextChange(new CascadeChange(_a, Step.Append(_log, "1")));
        await WriteNextChange(new CascadeChange(_a, Step.Append(_log, "3")));

        await AddCommitsViaSync([CommitAt(first.DateTime.AddHours(1), new CascadeChange(_b, Step.Append(_log, "2")))]);

        (await Note(_log)).Should().Be("123");
        await this.AssertMatchesRegeneration();
    }
}
