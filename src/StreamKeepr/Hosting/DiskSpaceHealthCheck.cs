using Microsoft.Extensions.Diagnostics.HealthChecks;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Hosting;

/// <summary>
/// Readiness for both volumes (ADR-0014): the recordings volume against <c>Storage:MinFreeGb</c>
/// and the database volume against <c>Storage:DatabaseMinFreeGb</c>. Either below its minimum
/// is unhealthy, because no new part starts; either below twice its minimum degrades.
/// </summary>
public sealed class DiskSpaceHealthCheck(DiskGuard disk) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        Volume[] volumes =
        [
            new("recordings", disk.FreeBytes, disk.MinFreeGb),
            new("the data volume", disk.DatabaseFreeBytes, disk.DatabaseMinFreeGb),
        ];

        string text = string.Join("; ", volumes.Select(volume => volume.Text));
        Volume[] full = [.. volumes.Where(volume => !DiskGuard.HasRoom(volume.FreeBytes, volume.MinFreeGb))];

        HealthCheckResult result =
            full.Length > 0 ? HealthCheckResult.Unhealthy(
                $"{text}; recording paused: {string.Join(", ", full.Select(volume => $"{volume.Name} below {volume.MinFreeGb} GB"))}.") :
            volumes.Any(volume => !DiskGuard.HasRoom(volume.FreeBytes, volume.MinFreeGb * 2))
                ? HealthCheckResult.Degraded(text) :
            HealthCheckResult.Healthy(text);

        return Task.FromResult(result);
    }

    private sealed record Volume(string Name, long FreeBytes, int MinFreeGb)
    {
        public string Text => $"{FreeBytes / DiskGuard.BytesPerGib} GB free for {Name}";
    }
}
