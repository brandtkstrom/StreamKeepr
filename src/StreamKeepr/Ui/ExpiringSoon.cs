namespace StreamKeepr.Ui;

/// <summary>
/// The expiry window shared by Home's "Expiring soon" row and the library rows (ADR-0017):
/// which sessions are inside it and how they say when they go. A view holds no expiry for an
/// open, kept or Off-retention session, so <see cref="RecordingView.ExpiresAt"/> alone decides.
/// </summary>
public static class ExpiringSoon
{
    /// <summary>How far ahead of its expiry a session joins the row.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>
    /// Every session expiring within <see cref="Window"/> of <paramref name="now"/>, including
    /// ones already expired that the sweep has not deleted yet. Soonest first, never capped.
    /// </summary>
    public static IEnumerable<RecordingView> Within(IEnumerable<RecordingView> recordings, DateTimeOffset now) =>
        recordings
            .Where(recording => recording.ExpiresAt is { } expiry && InWindow(expiry, now))
            .OrderBy(recording => recording.ExpiresAt)
            .ThenBy(recording => recording.Id, StringComparer.Ordinal);

    /// <summary>
    /// The phrase a library row appends while its session is inside the window, or null when the
    /// session has no expiry or is outside it. It is <see cref="Countdown"/> itself, so the drawer
    /// and Home never say it differently.
    /// </summary>
    public static string? Phrase(RecordingView recording, DateTimeOffset now) =>
        recording.ExpiresAt is { } expiry && InWindow(expiry, now)
            ? Countdown(expiry, now)
            : null;

    /// <summary>
    /// "Expires in 5h 12m", "Expires in 12m", or "Deleting soon" once the expiry has been
    /// reached (the sweep runs hourly, so it can show for up to an hour). The text never promises more time than is left: a partial minute rounds up only under an hour. Hours and minutes use the design
    /// system's duration format ("2h 14m"); a whole hour drops the minutes ("5h").
    /// </summary>
    public static string Countdown(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        TimeSpan left = expiresAt - now;
        if (left <= TimeSpan.Zero)
            return "Deleting soon";

        // Under an hour a partial minute rounds up ("1m", never "0m"); from an hour up it
        // rounds down, so "24h" is never shown for a session with a second less than that.
        int minutes = left < TimeSpan.FromHours(1)
            ? (int)Math.Ceiling(left.TotalMinutes)
            : (int)left.TotalMinutes;
        (int hours, int rest) = Math.DivRem(minutes, 60);
        return hours == 0 ? $"Expires in {rest}m"
            : rest == 0 ? $"Expires in {hours}h"
            : $"Expires in {hours}h {rest}m";
    }

    // The one window rule: Home's row selects by it and a library row phrases by it.
    private static bool InWindow(DateTimeOffset expiresAt, DateTimeOffset now) => expiresAt <= now + Window;
}
