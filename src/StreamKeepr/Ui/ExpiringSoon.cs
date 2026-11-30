namespace StreamKeepr.Ui;

/// <summary>
/// The Home "Expiring soon" row (ADR-0017): which sessions belong in it and how its cards say
/// when they go. A view holds no expiry for an open, kept or Off-retention session, so
/// <see cref="RecordingView.ExpiresAt"/> alone decides.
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
            .Where(recording => recording.ExpiresAt is { } expiry && expiry <= now + Window)
            .OrderBy(recording => recording.ExpiresAt)
            .ThenBy(recording => recording.Id, StringComparer.Ordinal);

    /// <summary>
    /// "Expires in 5 h", "Expires in 12 min", or "Deleting soon" once the expiry has been
    /// reached. Hours round down and minutes round up, so the text never promises more time than
    /// is left.
    /// </summary>
    public static string Countdown(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        TimeSpan left = expiresAt - now;
        if (left <= TimeSpan.Zero)
            return "Deleting soon";

        return left < TimeSpan.FromHours(1)
            ? $"Expires in {(int)Math.Ceiling(left.TotalMinutes)} min"
            : $"Expires in {(int)left.TotalHours} h";
    }
}
