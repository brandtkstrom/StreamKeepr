using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Serilog;
using StreamKeepr.Hosting;
using StreamKeepr.Infrastructure.Telemetry;
using StreamKeepr.Tests.Hosting;

namespace StreamKeepr.Tests.Telemetry;

[Collection("Telemetry")]
public sealed class OtlpLogExportTests
{
    private static readonly TimeSpan ExportTimeout = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(null, "http://collector:4317")]
    [InlineData("false", "http://collector:4317")]
    [InlineData("true", null)]
    [InlineData("true", "")]
    [InlineData("true", "not a url")]
    [InlineData("true", "ftp://collector:4317")]
    public void No_sink_without_enabled_telemetry_and_a_usable_endpoint(string? enabled, string? endpoint)
    {
        bool added = StreamKeeprLogging.AddOtlpLogSink(
            new LoggerConfiguration(),
            Config((StreamKeeprTelemetry.EnabledSetting, enabled), (TelemetryEndpoint.Setting, endpoint)),
            Production());

        Assert.False(added);
    }

    [Fact]
    public async Task Enabled_sink_exports_logs_with_resource_trace_context_and_headers()
    {
        await using OtlpLogReceiver receiver = await OtlpLogReceiver.StartAsync();
        var loggerConfiguration = new LoggerConfiguration();

        bool added = StreamKeeprLogging.AddOtlpLogSink(
            loggerConfiguration,
            Config(
                (StreamKeeprTelemetry.EnabledSetting, "true"),
                (TelemetryEndpoint.Setting, receiver.Endpoint),
                ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"),
                ("OTEL_EXPORTER_OTLP_HEADERS", "x-otlp-api-key=test-key"),
                // Traces and metrics ignore these; logs must keep the same identity.
                ("OTEL_SERVICE_NAME", "impostor-service"),
                ("OTEL_RESOURCE_ATTRIBUTES", "service.name=impostor-attribute")),
            Production());

        Assert.True(added);
        using var source = new ActivitySource("OtlpLogExportTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        string traceId;
        using (Serilog.Core.Logger logger = loggerConfiguration.CreateLogger())
        using (Activity activity = source.StartActivity("work")!)
        {
            traceId = activity.TraceId.ToHexString();
            logger.ForContext("SourceContext", "StreamKeepr.Tests.ExportSource")
                .Information("Part {Part} started for {Channel}", 3, "exportchannel");
        }

        OtlpLogReceiver.Export logExport = await receiver.WaitForLogAsync("exportchannel", ExportTimeout);
        Assert.Equal("test-key", logExport.Headers["x-otlp-api-key"]);
        Assert.Contains(StreamKeeprTelemetry.ServiceName, logExport.Body, StringComparison.Ordinal);
        Assert.Contains("production", logExport.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("impostor", logExport.Body, StringComparison.Ordinal);
        Assert.Contains("Part {Part} started for {Channel}", logExport.Body, StringComparison.Ordinal);
        // Grafana's dashboard filters on SourceContext, which the sink drops by default.
        Assert.Contains("SourceContext", logExport.Body, StringComparison.Ordinal);
        // Trace IDs travel as 16 raw bytes, so look for them in the raw bytes' string form.
        string rawTraceId = System.Text.Encoding.UTF8.GetString(Convert.FromHexString(traceId));
        Assert.Contains(rawTraceId, logExport.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Unreachable_endpoint_never_throws_into_the_app()
    {
        var loggerConfiguration = new LoggerConfiguration();
        StreamKeeprLogging.AddOtlpLogSink(
            loggerConfiguration,
            Config(
                (StreamKeeprTelemetry.EnabledSetting, "true"),
                // Port 9 (discard) on loopback is closed on CI and developer machines.
                (TelemetryEndpoint.Setting, "http://127.0.0.1:9"),
                ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf")),
            Production());

        var elapsed = Stopwatch.StartNew();
        using (Serilog.Core.Logger logger = loggerConfiguration.CreateLogger())
            logger.Information("dropped");

        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15), $"Disposing took {elapsed.Elapsed}.");
    }

    [Theory]
    [InlineData("http/protobuf")]
    [InlineData("grpc")]
    public async Task A_stalled_endpoint_holds_each_export_only_for_the_otlp_timeout(string protocol)
    {
        await using OtlpLogReceiver receiver = await OtlpLogReceiver.StartAsync(
            hang: true, grpc: protocol == "grpc");
        var loggerConfiguration = new LoggerConfiguration();
        StreamKeeprLogging.AddOtlpLogSink(
            loggerConfiguration,
            Config(
                (StreamKeeprTelemetry.EnabledSetting, "true"),
                (TelemetryEndpoint.Setting, receiver.Endpoint),
                ("OTEL_EXPORTER_OTLP_PROTOCOL", protocol),
                ("OTEL_EXPORTER_OTLP_TIMEOUT", "500")),
            Production());

        var elapsed = Stopwatch.StartNew();
        using (Serilog.Core.Logger logger = loggerConfiguration.CreateLogger())
        {
            for (int i = 0; i < 50; i++)
                logger.Information("Stalled {Index}", i);
        }

        // Disposal flushes what is queued; each attempt must give up at the OTLP timeout
        // (as trace and metric exports do), not at a client default of 30-100 s, so a
        // stalled collector cannot outlast the container's stop grace period.
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Disposing took {elapsed.Elapsed}.");
    }

    [Fact]
    public async Task Telemetry_enabled_host_exports_its_logs()
    {
        await using OtlpLogReceiver receiver = await OtlpLogReceiver.StartAsync();
        using var factory = new StreamKeeprAppFactory(
            overrides: new Dictionary<string, string?>
            {
                [TelemetryEndpoint.Setting] = receiver.Endpoint,
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            },
            telemetry: true);

        using HttpClient client = factory.CreateClient();
        using (await client.GetAsync("/health/live")) { }

        // Program logs this line once the host has started.
        OtlpLogReceiver.Export logExport = await receiver.WaitForLogAsync("OpenTelemetry {State}", ExportTimeout);
        Assert.Contains(StreamKeeprTelemetry.ServiceName, logExport.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_with_an_unreachable_endpoint_starts_and_stays_healthy()
    {
        using var factory = new StreamKeeprAppFactory(
            overrides: new Dictionary<string, string?>
            {
                [TelemetryEndpoint.Setting] = "http://127.0.0.1:9",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            },
            telemetry: true);

        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage live = await client.GetAsync("/health/live");
        using HttpResponseMessage ready = await client.GetAsync("/health/ready");

        Assert.Equal(System.Net.HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, ready.StatusCode);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    private static IHostEnvironment Production() =>
        new HostingEnvironment { EnvironmentName = Environments.Production };
}
