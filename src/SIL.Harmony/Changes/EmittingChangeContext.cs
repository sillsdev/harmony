namespace SIL.Harmony.Changes;

/// <summary>
/// A change context that takes dynamic changes. Every context Harmony passes to
/// <see cref="IChange.ApplyChange"/> and <see cref="IChange.NewEntity"/> is one. A test that applies a change against
/// its own <see cref="IChangeContext"/> implements this as well, to see what the change emits.
/// </summary>
public interface IEmittingChangeContext : IChangeContext
{
    /// <inheritdoc cref="EmittingChangeContextExtensions.Emit"/>
    void Emit(IChange change);
}

public static class EmittingChangeContextExtensions
{
    /// <summary>
    /// Emits a dynamic change: a change to another entity that follows from the one applying now. Harmony applies it
    /// after the current change, behind anything emitted before it, and before the next change of the commit. Its
    /// result is stored under the same commit, as if the commit had contained it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dynamic change is never stored or synced. Every client derives it again whenever it replays the commit, so
    /// it must depend only on the emitting change and on what <paramref name="context"/> returns, never on the clock,
    /// a random value or anything outside the context. Its type needs no <c>$type</c> name and is not listed in a
    /// model version.
    /// </para>
    /// <para>
    /// It applies like an authored change, with one difference: an edit of an entity that never existed is skipped
    /// instead of throwing. It applies to a deleted entity, so check <see cref="IChangeContext.IsObjectDeleted"/>
    /// first when that matters.
    /// </para>
    /// <para>
    /// When it creates an entity, set <see cref="Config.HarmonyConfig.MissingEntityHandling"/> to
    /// <see cref="Config.MissingEntityHandling.Skip"/>: a commit that arrives late can make replay stop creating the
    /// entity, and an authored edit of it would otherwise fail the sync.
    /// </para>
    /// <para>
    /// A change that starts emitting, or emits something different, changes how history replays: list its type in a
    /// new model version, usually with <c>invalidateFrom: 0</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">the context is a test double that doesn't implement <see cref="IEmittingChangeContext"/></exception>
    public static void Emit(this IChangeContext context, IChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (context is not IEmittingChangeContext emittingContext)
        {
            throw new NotSupportedException(
                $"{context.GetType().Name} can't take an emitted change. Implement {nameof(IEmittingChangeContext)} on it to record what a change emits.");
        }

        emittingContext.Emit(change);
    }
}
