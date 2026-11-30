using System.ComponentModel.DataAnnotations;
using StreamKeepr.Infrastructure.Retention;

namespace StreamKeepr.Configuration;

/// <summary>
/// First-start value for the retention period (ADR-0017). It is read once, when the record store
/// has no retention setting yet; after that the stored value is authoritative.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    /// <summary>Whole days from 1 to 365; absent means Off.</summary>
    [Range(IRetention.MinDays, IRetention.MaxDays)] public int? Days { get; set; }
}
