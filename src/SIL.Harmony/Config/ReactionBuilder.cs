using SIL.Harmony.Changes;

namespace SIL.Harmony.Config;

/// <summary>
/// A rule that produces dynamic changes when an entity of type <typeparamref name="T"/> changes state. Read what
/// changed from <paramref name="before"/> and <paramref name="after"/>, and emit with
/// <see cref="EmittingChangeContextExtensions.Emit"/>.
/// </summary>
/// <param name="before">the entity before the change, deleted or not; null when the change created it</param>
/// <param name="after">the entity as the change left it. Neither entity may be modified: emit a change instead.</param>
public delegate ValueTask Reaction<in T>(T? before, T after, IChangeContext context) where T : class;

public sealed class RegisteredReaction
{
    internal RegisteredReaction(string name, int order, Type entityType, Func<object?, object, IChangeContext, ValueTask> invoke)
    {
        Name = name;
        Order = order;
        EntityType = entityType;
        Invoke = invoke;
    }

    /// <summary>identifies the reaction in the model version check</summary>
    public string Name { get; }
    /// <summary>where the reaction runs among those of its entity type, lowest first</summary>
    public int Order { get; }
    public Type EntityType { get; }
    internal Func<object?, object, IChangeContext, ValueTask> Invoke { get; }
}

/// <summary>
/// Registers reactions. A reaction runs during replay each time a change, authored or dynamic, leaves a new state for
/// an entity of its type: an edit, a create, a delete or a revive. It runs after the change and before anything the
/// change emitted is applied, and what it emits joins the same queue behind what the change emitted.
/// </summary>
/// <remarks>
/// <para>
/// A reaction is part of how history replays, exactly like the body of a change. It must be deterministic, and must
/// decide for itself whether the state change concerns it: compare <c>before</c> and <c>after</c> and return when
/// nothing it cares about differs, or it reacts to the changes it emits itself until
/// <see cref="HarmonyConfig.MaxCascadeDepth"/> stops it.
/// </para>
/// <para>
/// Adding, removing, reordering or changing a reaction needs a new model version that lists the change types whose
/// replay it affects, usually with <c>invalidateFrom: 0</c>.
/// </para>
/// </remarks>
public class ReactionBuilder
{
    private bool _frozen;
    private readonly List<RegisteredReaction> _reactions = [];
    private readonly Dictionary<Type, RegisteredReaction[]> _byEntityType = [];

    /// <summary>every registered reaction, ordered by entity type name, then order</summary>
    public IReadOnlyList<RegisteredReaction> Reactions =>
        [.. _reactions.OrderBy(r => r.EntityType.FullName, StringComparer.Ordinal).ThenBy(r => r.Order)];

    /// <summary>Registers a reaction to state changes of <typeparamref name="T"/> entities.</summary>
    /// <param name="name">unique among all reactions, and kept stable: it is stored in the database</param>
    /// <param name="order">
    /// Reactions of one entity type run lowest first. It is explicit, and unique per entity type, so that moving a
    /// registration in code can't change the order history replays in. Leave gaps to fit later reactions in between.
    /// </param>
    public ReactionBuilder On<T>(string name, int order, Reaction<T> reaction) where T : class
    {
        CheckFrozen();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(reaction);
        if (_reactions.Find(r => r.Name == name) is { } sameName)
            throw new ArgumentException($"A reaction named {name} is already registered, on {sameName.EntityType.Name}", nameof(name));
        if (_reactions.Find(r => r.EntityType == typeof(T) && r.Order == order) is { } sameOrder)
            throw new ArgumentException(
                $"Reaction {name} has order {order} on {typeof(T).Name}, which reaction {sameOrder.Name} already uses. " +
                "The order decides which reaction runs first, so each one on an entity type needs its own.", nameof(order));

        _reactions.Add(new RegisteredReaction(name, order, typeof(T),
            (before, after, context) => reaction((T?)before, (T)after, context)));
        return this;
    }

    /// <summary>
    /// The reactions to run for an entity of this type, in the order to run them: those registered for the type itself
    /// or a type it derives from or implements.
    /// </summary>
    internal RegisteredReaction[] For(Type entityType)
    {
        if (_reactions.Count == 0) return [];
        lock (_byEntityType)
        {
            if (_byEntityType.TryGetValue(entityType, out var reactions)) return reactions;
            //the name breaks a tie between a reaction on the type and one on its base type, which may share an order
            reactions = [.. _reactions.Where(r => r.EntityType.IsAssignableFrom(entityType))
                .OrderBy(r => r.Order).ThenBy(r => r.Name, StringComparer.Ordinal)];
            if (_frozen) _byEntityType[entityType] = reactions;
            return reactions;
        }
    }

    /// <summary>removes every reaction, so a test can be the app as it was before it had them</summary>
    internal void Clear()
    {
        CheckFrozen();
        _reactions.Clear();
    }

    internal void Freeze()
    {
        _frozen = true;
    }

    private void CheckFrozen()
    {
        if (_frozen) throw new InvalidOperationException($"{nameof(ReactionBuilder)} is frozen");
    }
}
