using SIL.Harmony.Config;

namespace SIL.Harmony;

/// <param name="StoredVersion">the model version stored in the database before the call, 0 when none was stored</param>
/// <param name="CurrentVersion">the model version of the current config, which is now stored</param>
/// <param name="FullRegeneration">true when all snapshots were regenerated, because of a major version or a downgrade</param>
/// <param name="OldestInvalidatedCommit">
/// the oldest commit with a change the upgrade invalidated, snapshots were rebuilt from the checkpoint before it.
/// The first commit on a full regeneration, null when nothing was replayed
/// </param>
public record ModelVersionReconcileResult(
    int StoredVersion,
    int CurrentVersion,
    bool FullRegeneration,
    Commit? OldestInvalidatedCommit)
{
    public bool Changed => StoredVersion != CurrentVersion;
}

/// <summary>
/// The model versions that were applied to the snapshots of a database, stored in the local state.
/// Names aren't stored, so renaming a version doesn't count as a modification.
/// </summary>
/// <param name="Reactions">
/// The reactions the app had registered when <paramref name="Version"/> was applied, ordered by name. Null in a
/// database last written before reactions existed, which is the same as none.
/// </param>
internal record StoredModelVersions(int Version, StoredModelVersion[] Versions, StoredReaction[]? Reactions = null)
{
    public const string LocalStateKey = "harmony:modelVersions";
    public static StoredModelVersions From(IReadOnlyList<ModelVersion> versions, IReadOnlyList<RegisteredReaction> reactions)
    {
        return new StoredModelVersions(versions[^1].Number,
            versions.Select(v => new StoredModelVersion(v.Major, v.Changes.ToArray())).ToArray(),
            StoredReaction.From(reactions));
    }
}

/// <summary>
/// What identifies a reaction for the check that a reaction can't change without a new model version: its name, the
/// entity type it runs for, and where it runs among the reactions of that type. Its code can't be compared, so
/// changing what a reaction does without a new model version goes unnoticed, as it does for a change type.
/// </summary>
/// <param name="EntityType">the name of the class or interface the reaction is registered for, without its namespace</param>
internal record StoredReaction(string Name, int Order, string? EntityType = null)
{
    public static StoredReaction[] From(IReadOnlyList<RegisteredReaction> reactions)
    {
        return [.. reactions.Select(r => new StoredReaction(r.Name, r.Order, r.EntityType.Name)).OrderBy(r => r.Name, StringComparer.Ordinal)];
    }
}

internal record StoredModelVersion(bool Major, ModelVersionChange[] Changes)
{
    public bool SameAs(ModelVersion version)
    {
        return Major == version.Major && Changes.SequenceEqual(version.Changes);
    }
}
