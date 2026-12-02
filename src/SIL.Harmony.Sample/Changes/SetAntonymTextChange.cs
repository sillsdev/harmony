using SIL.Harmony.Changes;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Sample.Changes;

/// <summary>
/// Updates a word's copy of its antonym's text. Only ever emitted, by <see cref="CrdtSampleKernel.UpdateAntonymText"/>,
/// so unlike an authored change it has no <c>$type</c> name and no model version lists it.
/// </summary>
public class SetAntonymTextChange(Guid entityId, string antonymText) : EditChange<Word>(entityId)
{
    public override ValueTask ApplyChange(Word entity, IChangeContext context)
    {
        entity.AntonymText = antonymText;
        return ValueTask.CompletedTask;
    }
}
