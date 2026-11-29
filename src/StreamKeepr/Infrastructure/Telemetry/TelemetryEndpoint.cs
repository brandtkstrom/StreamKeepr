namespace StreamKeepr.Infrastructure.Telemetry;

/// <summary>
/// The one rule for whether <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is usable. Traces, metrics
/// and logs all export only when it is, so telemetry never falls back to a library default.
/// </summary>
internal static class TelemetryEndpoint
{
    public const string Setting = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>An absolute http(s) URI, or null when the value is missing or unusable.</summary>
    public static Uri? Parse(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            && uri.Scheme is "http" or "https"
                ? uri
                : null;
}
