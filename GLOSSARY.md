# Harmony

A CRDT library: clients record changes in commits, and every client replays the same ordered commits into the same snapshots.

## Language

**Authored change**:
A change a client wrote into a commit. It is stored and synced.
_Avoid_: Static change, stored change

**Dynamic change**:
A change replay derives from the effect of another change. It is never stored in a commit or synced; its snapshots belong to the commit that caused it.
_Avoid_: Derived change, side effect, emitted change

**Emit**:
To produce a dynamic change. A change emits while it applies, authored or dynamic, and a reaction emits when it runs.

**Cascade**:
One authored change and every dynamic change it caused, directly or through other dynamic changes. It applies as a unit, before the next authored change of the commit.

**Reaction**:
A rule registered for an entity type that produces dynamic changes when an entity of that type changes state. The delete cascade is Harmony's built-in reaction.
_Avoid_: Trigger, hook, listener
