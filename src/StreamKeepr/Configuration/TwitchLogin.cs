using System.Text.RegularExpressions;
using System.Diagnostics.CodeAnalysis;

namespace StreamKeepr.Configuration;

/// <summary>The one authoritative Twitch login normalization and validation rule.</summary>
public static class TwitchLogin
{
    private static readonly Regex Pattern = new(
        "^[a-z0-9_]{1,25}$", RegexOptions.CultureInvariant);

    public static string Normalize(string? login) =>
        (login ?? "").Trim().ToLowerInvariant();

    public static bool IsValid([NotNullWhen(true)] string? login) => login is not null && Pattern.IsMatch(login);
}
