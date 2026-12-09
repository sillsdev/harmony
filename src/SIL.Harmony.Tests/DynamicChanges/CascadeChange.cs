using System.Text.Json.Serialization;
using SIL.Harmony.Changes;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Tests.DynamicChanges;

public enum StepKind
{
    /// <summary>appends <see cref="Step.Text"/> to a word's note, then emits <see cref="Step.Then"/></summary>
    AppendNote,
    /// <summary>creates, or revives, a word whose text is <see cref="Step.Text"/></summary>
    CreateWord,
    DeleteWord,
    /// <summary>a change for a <see cref="Definition"/>, which is the wrong type when the target is a word</summary>
    SetDefinitionPartOfSpeech,
    Throw,
    /// <summary>emits <see cref="Step.Then"/>, then produces a <see cref="Tag"/>, which is the wrong type when the target is a word</summary>
    EmitThenCreateTag,
    /// <summary>emits itself forever</summary>
    Loop,
}

/// <summary>
/// One dynamic change in a test cascade, as data: a commit is read back from JSON when history is replayed, so what a
/// change emits has to be rebuilt from what the authored change stored.
/// </summary>
public record Step(StepKind Kind, Guid Target, string Text = "", Step[]? Then = null)
{
    public static Step Append(Guid target, string text, params Step[] then) => new(StepKind.AppendNote, target, text, then);
    public static Step Create(Guid target, string text) => new(StepKind.CreateWord, target, text);
    public static Step Delete(Guid target) => new(StepKind.DeleteWord, target);
    public static Step WrongType(Guid target) => new(StepKind.SetDefinitionPartOfSpeech, target, "noun");
    public static Step Throw(Guid target) => new(StepKind.Throw, target);
    public static Step EmitThenCreateTag(Guid target, params Step[] then) => new(StepKind.EmitThenCreateTag, target, "", then);
    public static Step Loop(Guid target) => new(StepKind.Loop, target);

    public IChange ToChange() => Kind switch
    {
        StepKind.AppendNote => new CascadeChange(Target, Text, Then ?? []),
        StepKind.CreateWord => new NewWordChange(Target, Text),
        StepKind.DeleteWord => new DeleteChange<Word>(Target),
        StepKind.SetDefinitionPartOfSpeech => new SetDefinitionPartOfSpeechChange(Target, Text),
        StepKind.Throw => new ThrowingChange(Target),
        StepKind.EmitThenCreateTag => new EmitThenCreateTagChange(Target, Then ?? []),
        StepKind.Loop => new LoopChange(Target),
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };
}

/// <summary>
/// Appends <see cref="Text"/> to a word's note, then emits each of <see cref="Then"/>. Appending rather than setting
/// makes the order changes applied in readable from the note. Authored in a commit it is the root of a cascade; the same
/// type is what an <see cref="StepKind.AppendNote"/> step emits.
/// </summary>
[method: JsonConstructor]
public class CascadeChange(Guid entityId, string text, Step[] then) : EditChange<Word>(entityId), ISelfNamedType<CascadeChange>
{
    public string Text { get; } = text;
    public Step[] Then { get; } = then;

    public CascadeChange(Guid entityId, params Step[] then) : this(entityId, "", then)
    {
    }

    public override ValueTask ApplyChange(Word entity, IChangeContext context)
    {
        entity.Note += Text;
        foreach (var step in Then)
        {
            context.Emit(step.ToChange());
        }

        return ValueTask.CompletedTask;
    }
}

public class ThrowingChange(Guid entityId) : EditChange<Word>(entityId)
{
    public override ValueTask ApplyChange(Word entity, IChangeContext context) =>
        throw new InvalidOperationException("this change always throws");
}

/// <summary>appends a dot to the word's note and emits itself again</summary>
/// <summary>declares no entity type, so replay can only reject it once it has run and emitted</summary>
public class EmitThenCreateTagChange(Guid entityId, Step[] then) : IChange
{
    public Guid EntityId { get; set; } = entityId;
    public Type? EntityType => null;

    public ValueTask ApplyChange(IObjectBase entity, IChangeContext context) => ValueTask.CompletedTask;

    public ValueTask<IObjectBase> NewEntity(Commit commit, IChangeContext context)
    {
        foreach (var step in then)
        {
            context.Emit(step.ToChange());
        }

        return ValueTask.FromResult<IObjectBase>(new Tag { Id = EntityId, Text = "a tag" });
    }

    public bool SupportsApplyChange() => false;

    public bool SupportsNewEntity() => true;
}

public class LoopChange(Guid entityId) : EditChange<Word>(entityId)
{
    public override ValueTask ApplyChange(Word entity, IChangeContext context)
    {
        entity.Note += ".";
        context.Emit(new LoopChange(EntityId));
        return ValueTask.CompletedTask;
    }
}
