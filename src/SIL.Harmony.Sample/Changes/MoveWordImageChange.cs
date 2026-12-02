using SIL.Harmony.Changes;
using SIL.Harmony.Entities;
using SIL.Harmony.Sample.Models;

namespace SIL.Harmony.Sample.Changes;

/// <summary>
/// Moves an image from the word that holds it to another word. An example of emitting a dynamic change: one authored
/// change that edits two entities.
/// </summary>
/// <remarks>
/// The move is authored against the word holding the image and only carries ids. Taking the image off one word and
/// putting it on the other as two authored changes would let two clients that move the same image at the same time
/// leave it on both targets. Here the second move in commit order finds the image gone and does nothing, so there is
/// one image afterwards whichever order the commits arrive in.
/// </remarks>
/// <param name="entityId">the word that holds the image</param>
public class MoveWordImageChange(Guid entityId, Guid imageId, Guid toWordId) : EditChange<Word>(entityId), ISelfNamedType<MoveWordImageChange>
{
    public Guid ImageId { get; } = imageId;
    public Guid ToWordId { get; } = toWordId;

    public override async ValueTask ApplyChange(Word entity, IChangeContext context)
    {
        //an earlier move, or a delete of the image, got here first
        if (entity.ImageResourceId != ImageId) return;
        //an emitted change applies to a deleted entity, so the image would be lost with the word
        if (await context.IsObjectDeleted(ToWordId)) return;

        entity.ImageResourceId = null;
        context.Emit(new AddWordImageChange(ToWordId, ImageId));
    }
}
