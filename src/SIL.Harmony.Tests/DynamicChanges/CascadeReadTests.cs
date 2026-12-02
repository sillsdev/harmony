using Microsoft.Extensions.Logging.Abstractions;
using SIL.Harmony.Changes;
using SIL.Harmony.Db;
using SIL.Harmony.Sample.Models;
using SIL.Harmony.Tests.Mocks;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>what a change reads through its context while a cascade is part way through</summary>
public class CascadeReadTests : CommitTestBase
{
    private class EmitChange(Guid entityId, params IChange[] changes) : EditChange<Word>(entityId)
    {
        public override ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            foreach (var change in changes) context.Emit(change);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>records the note of every word a query returns while it applies</summary>
    private class RecordNotesChange(Guid entityId) : EditChange<Word>(entityId)
    {
        public List<string?> Notes { get; } = [];

        public override async ValueTask ApplyChange(Word entity, IChangeContext context)
        {
            await foreach (var word in context.GetObjectsOfType<Word>(nameof(Word))) Notes.Add(word.Note);
        }
    }

    [Fact]
    public async Task AQueryDuringACascadeReturnsEachEntityOnceInItsNewestState()
    {
        var a = new Word { Id = Guid.NewGuid(), Text = "a", Note = "a baseline" };
        var b = new Word { Id = Guid.NewGuid(), Text = "b", Note = "b baseline" };
        var baselineCommit = NextCommit();
        var baseline = new FakeSnapshotView([.. new[] { a, b }.Select(w => new ObjectSnapshot(w, baselineCommit, isRoot: true))]);
        var record = new RecordNotesChange(a.Id);
        var commit = NextCommit(
            SetWordNote(a.Id, "a replayed"),
            new EmitChange(a.Id, SetWordNote(b.Id, "b staged"), SetWordNote(a.Id, "a staged"), record));

        await SnapshotWorker.ComputeNewSnapshotsAndCheckpoints(baseline, [commit], SampleConfig, NullLogger.Instance);

        record.Notes.Should().BeEquivalentTo("a staged", "b staged");
    }
}
