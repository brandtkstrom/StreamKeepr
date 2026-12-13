namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// What opening a session found. The store, not the caller, knows whether a broadcast already has
/// parts on disk, so the answer carries where recording continues.
/// </summary>
/// <param name="Reopened">True when the store already held a record for this session id.</param>
/// <param name="NextPart">
/// The part the recorder writes next: one past the highest part already in the folder, so a
/// re-observed session appends instead of restarting over its own media.
/// </param>
public readonly record struct SessionOpen(bool Reopened, int NextPart);
