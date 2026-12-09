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
/// <param name="adoptDefinitionId">a definition that moves to the target word along with the note</param>
public class MoveNoteChange(Guid entityId, Guid toWordId, bool createTarget = false, Guid? adoptDefinitionId = null) : EditChange<Word>(entityId), ISelfNamedType<MoveNoteChange>
{
    public Guid ToWordId { get; } = toWordId;
    public bool CreateTarget { get; } = createTarget;
    public Guid? AdoptDefinitionId { get; } = adoptDefinitionId;

    public override ValueTask ApplyChange(Word entity, IChangeContext context)
    {
        if (entity.Note is not { } note) return ValueTask.CompletedTask;
        entity.Note = null;
        IChange addToTarget = CreateTarget ? new NewWordChange(ToWordId, note) : new SetWordNoteChange(ToWordId, note);
        context.Emit(addToTarget);
        if (AdoptDefinitionId is { } definitionId) context.Emit(new MoveDefinitionChange(definitionId, ToWordId));
        return ValueTask.CompletedTask;
    }
}

/// <summary>moves a definition to another word, which no change of the sample does</summary>
public class MoveDefinitionChange(Guid entityId, Guid wordId) : EditChange<Definition>(entityId), ISelfNamedType<MoveDefinitionChange>
{
    public Guid WordId { get; } = wordId;

    public override ValueTask ApplyChange(Definition entity, IChangeContext context)
    {
        //WordId is init-only because the sample never moves a definition
        typeof(Definition).GetProperty(nameof(Definition.WordId))!.SetValue(entity, WordId);
        return ValueTask.CompletedTask;
    }
}
