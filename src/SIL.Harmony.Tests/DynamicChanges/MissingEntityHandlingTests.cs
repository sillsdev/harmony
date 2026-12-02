using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SIL.Harmony.Config;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Helpers;
using SIL.Harmony.Tests.Mocks;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// A dynamic change can create an entity, and a user can then edit it. A commit that arrives late can make replay stop
/// creating the entity, which leaves the user's edit without a target. The app chooses whether replay throws or skips.
/// </summary>
public class MissingEntityHandlingTests
{
    private sealed class Model(MissingEntityHandling? handling, RecordingLoggerProvider logs) : DataModelTestBase(configure: services =>
    {
        services.AddLogging(logging => logging.AddProvider(logs));
        if (handling is { } value) services.Configure<HarmonyConfig>(config => config.MissingEntityHandling = value);
        TestChanges.Register(services);
    })
    {
        public Guid A { get; } = Guid.NewGuid();
        public Guid B { get; } = Guid.NewGuid();
        public Guid Created { get; } = Guid.NewGuid();
        public Commit Edit { get; private set; } = null!;
        private Commit _noteSet = null!;

        /// <summary>a move of a's note creates a word, and the user edits that word</summary>
        public async Task<Model> WithAnEditOfAnEntityADynamicChangeCreated()
        {
            await WriteNextChange(SetWord(A, "a"));
            await WriteNextChange(SetWord(B, "b"));
            _noteSet = await WriteNextChange(SetWordNote(A, "the note"));
            await WriteNextChange(new MoveNoteChange(A, Created, createTarget: true));
            Edit = await WriteNextChange(SetWordNote(Created, "edited"));
            return this;
        }

        /// <summary>a move that sorts before the creating one and takes the note first, so replay no longer creates the word</summary>
        public Task LateMoveToB() => AddCommitsViaSync([CommitAt(_noteSet.DateTime.AddHours(1), new MoveNoteChange(A, B))]);

        public Task SyncEditOf(Guid id) => AddCommitsViaSync([BuildCommit(Guid.NewGuid(), NextDate(), [SetWordNote(id, "edited")])]);
    }

    [Fact]
    public void TheDefaultIsToThrow()
    {
        new HarmonyConfig().MissingEntityHandling.Should().Be(MissingEntityHandling.Throw);
    }

    [Fact]
    public async Task ByDefaultAnEditLeftWithoutItsEntityFailsTheSync()
    {
        await using var model = await new Model(null, new RecordingLoggerProvider()).WithAnEditOfAnEntityADynamicChangeCreated();

        var sync = model.LateMoveToB;

        await sync.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task WithSkipAnEditLeftWithoutItsEntityIsSkippedAndLogged()
    {
        var logs = new RecordingLoggerProvider();
        await using var model = await new Model(MissingEntityHandling.Skip, logs).WithAnEditOfAnEntityADynamicChangeCreated();
        (await model.DataModel.GetLatest<Word>(model.Created))!.Note.Should().Be("edited");

        await model.LateMoveToB();

        (await model.DataModel.GetLatest<Word>(model.Created)).Should().BeNull();
        (await model.DataModel.GetLatest<Word>(model.B))!.Note.Should().Be("the note");
        logs.Entries.Should().Contain(e => e.Level == LogLevel.Warning
                                           && e.Message.Contains(model.Edit.Id.ToString())
                                           && e.Message.Contains(model.Created.ToString())
                                           && e.Message.Contains(nameof(SetWordNoteChange)));
        await model.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task WithSkipChangesAfterTheSkippedOneStillApply()
    {
        await using var model = await new Model(MissingEntityHandling.Skip, new RecordingLoggerProvider()).WithAnEditOfAnEntityADynamicChangeCreated();
        await model.WriteNextChange(model.SetWord(model.A, "a again"));

        await model.LateMoveToB();

        (await model.DataModel.GetLatest<Word>(model.A))!.Text.Should().Be("a again");
        await model.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task WithSkipASyncedEditOfAnEntityThatNeverExistedIsSkipped()
    {
        await using var model = new Model(MissingEntityHandling.Skip, new RecordingLoggerProvider());
        var missing = Guid.NewGuid();

        await model.SyncEditOf(missing);

        (await model.DataModel.GetLatest<Word>(missing)).Should().BeNull();
        await model.AssertMatchesRegeneration();
    }

    [Fact]
    public async Task WithSkipAuthoringAnEditOfAnEntityThatNeverExistedStillThrows()
    {
        await using var model = new Model(MissingEntityHandling.Skip, new RecordingLoggerProvider());

        var author = async () => await model.WriteNextChange(model.SetWordNote(Guid.NewGuid(), "edited"));

        await author.Should().ThrowAsync<NotSupportedException>();
    }
}
