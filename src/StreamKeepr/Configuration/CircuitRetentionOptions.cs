using System.ComponentModel.DataAnnotations;

namespace StreamKeepr.Configuration;

/// <summary>
/// How long the server keeps a disconnected Blazor circuit, so a phone that was locked
/// (and lost its SignalR connection) resumes its session instead of reloading the page.
/// See docs/research/background-playback-on-lock.md §6.2–6.3.
/// </summary>
public sealed class CircuitRetentionOptions
{
    public const string SectionName = "Circuit";

    /// <summary>
    /// Minutes a disconnected circuit is retained. The framework default is 3; an hour covers
    /// a typical lock. Each retained circuit holds its component state in server memory.
    /// The cap of 1440 (one day) keeps a forgotten tab from pinning that memory indefinitely.
    /// </summary>
    [Range(1, 1440)] public int DisconnectedRetentionMinutes { get; set; } = 60;
}
