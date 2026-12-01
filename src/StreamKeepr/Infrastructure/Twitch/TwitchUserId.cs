namespace StreamKeepr.Infrastructure.Twitch;

/// <summary>
/// Resolves a channel login to the numeric Twitch user ID that emote providers and the badge
/// source key their channel catalogs by. The production implementation resolves from the stored
/// channel list first and Helix second, and its five-minute cache memoizes either result.
/// </summary>
internal interface ITwitchUserIdResolver
{
    /// <summary>Returns the numeric user ID, or null when the login cannot be resolved.</summary>
    Task<string?> ResolveAsync(string login, CancellationToken ct);
}

/// <summary>The validity rule for a numeric Twitch user ID.</summary>
internal static class TwitchUserId
{
    private const int MaxLength = 20;

    /// <summary>Twitch user IDs are numeric and at most 20 digits.</summary>
    public static bool IsValid(string? userId)
    {
        if (userId is not { Length: >= 1 } || userId.Length > MaxLength)
            return false;

        foreach (char c in userId)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }

        return true;
    }
}
