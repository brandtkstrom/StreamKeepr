namespace StreamKeepr.Infrastructure.Telemetry;

/// <summary>
/// Gives each OTLP log export the same deadline as trace and metric exports
/// (<c>OTEL_EXPORTER_OTLP_TIMEOUT</c>). The Serilog OTLP sink does not read that setting
/// and otherwise waits 30 s (gRPC) or 100 s (HTTP) per attempt, so a stalled collector
/// could hold shutdown's final flush past the container's stop grace period.
/// </summary>
/// <remarks>
/// The inner handler sends no trace-context headers: an export is not part of the
/// request whose log line it carries.
/// </remarks>
internal sealed class OtlpExportTimeoutHandler(TimeSpan timeout)
    : DelegatingHandler(new SocketsHttpHandler { ActivityHeadersPropagator = null })
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await base.SendAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The sink reports a failed batch through SelfLog and drops it; say why.
            throw new TimeoutException($"OTLP log export did not complete within {timeout}.");
        }
    }
}
