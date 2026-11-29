using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace StreamKeepr.Tests.Telemetry;

/// <summary>
/// A loopback OTLP/HTTP endpoint that accepts every export and records it. Bodies are
/// protobuf, whose strings are plain UTF-8, so tests match text without decoding.
/// </summary>
internal sealed class OtlpLogReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<Export> _exports = new();

    private OtlpLogReceiver(WebApplication app) => _app = app;

    public string Endpoint { get; private set; } = "";

    /// <param name="hang">When true, every export is read and then never answered, like a
    /// backend that accepts connections but has stalled.</param>
    /// <param name="grpc">Serve cleartext HTTP/2 only, as OTLP/gRPC clients expect;
    /// otherwise HTTP/1.1 for OTLP/HTTP.</param>
    public static async Task<OtlpLogReceiver> StartAsync(bool hang = false, bool grpc = false)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(
            System.Net.IPAddress.Loopback,
            0,
            listen => listen.Protocols = grpc ? HttpProtocols.Http2 : HttpProtocols.Http1));
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        var receiver = new OtlpLogReceiver(app);

        app.MapPost("/{**path}", async (HttpContext context) =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            receiver._exports.Enqueue(new Export(
                context.Request.Path.Value ?? "",
                context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                Encoding.UTF8.GetString(body.ToArray())));
            if (hang)
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            return Results.Ok();
        });

        await app.StartAsync();
        string address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        receiver.Endpoint = address;
        return receiver;
    }

    private IReadOnlyList<Export> LogExports =>
        _exports.Where(export => export.Path == "/v1/logs").ToArray();

    /// <summary>Waits for a log export whose body contains <paramref name="text"/>.</summary>
    public async Task<Export> WaitForLogAsync(string text, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Export? match = LogExports.FirstOrDefault(
                export => export.Body.Contains(text, StringComparison.Ordinal));
            if (match is not null)
                return match;

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"No OTLP log export containing '{text}' arrived within {timeout} " +
            $"({LogExports.Count} log exports received).");
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    internal sealed record Export(string Path, IReadOnlyDictionary<string, string> Headers, string Body);
}
