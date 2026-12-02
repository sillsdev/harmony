using SIL.Harmony.Changes;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.DynamicChanges;

/// <summary>
/// Moves a word's note to another word, and does nothing when the word has no note. Two moves of the same note are the
/// way a late commit makes a replay stop emitting: the earlier move takes the note, so the later one finds nothing.
/// </summary>
/// <param name="createTarget">the note becomes the text of a new word instead of the note of an existing one</param>
public class MoveNoteChange(Guid entityId, Guid toWordId, bool createTarget = false) : EditChange<Word>(entityId), ISelfNamedType<MoveNoteChange>
{
    public Guid ToWordId { get; } = toWordId;
    public bool CreateTarget { get; } = createTarget;

    public override ValueTask ApplyChange(Word entity, IChangeContext context)
    {
        if (entity.Note is not { } note) return ValueTask.CompletedTask;
        entity.Note = null;
        IChange addToTarget = CreateTarget ? new NewWordChange(ToWordId, note) : new SetWordNoteChange(ToWordId, note);
        context.Emit(addToTarget);
        return ValueTask.CompletedTask;
    }
}
