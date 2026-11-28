namespace StreamKeepr.Tests;

/// <summary>
/// The app-data sidecars the record store replaced (ADR-0014). Pinned here, independently of
/// production, so every "left inert" test names the real file; <c>RecordStoreStartupTests</c>
/// proves startup reports these exact names.
/// </summary>
internal static class LegacyAppDataFiles
{
    public const string Channels = "channels.json";
    public const string Progress = "progress.json";
    public const string AdminTokens = "admin-tokens.json";
    public const string EventSubConduit = "eventsub-conduit.json";
}
