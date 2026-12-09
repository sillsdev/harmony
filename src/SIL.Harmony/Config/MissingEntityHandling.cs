namespace SIL.Harmony.Config;

/// <summary>
/// Controls what replay does with an authored change that edits an entity which never existed, and can't create it.
/// </summary>
public enum MissingEntityHandling
{
    /// <summary>Throw, which fails the replay and the sync that started it (default).</summary>
    Throw,
    /// <summary>Skip the change and log a warning. A commit being authored on this client still throws.</summary>
    Skip,
}
