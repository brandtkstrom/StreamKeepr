using System.Net;
using StreamKeepr.Infrastructure.Catalogs;
using StreamKeepr.Infrastructure.Emotes;

namespace StreamKeepr.Tests.Emotes;

public sealed class EmoteJsonReaderTests
{
    private const string ProviderId = "test";
    private const string DisplayName = "Test Provider";
    private const string Path = "catalog";

    private sealed record Payload(string? Name = null);

    [Fact]
    public async Task Required_read_deserializes_a_web_cased_body_from_the_relative_path()
    {
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(EmoteTestData.Json("""{"Name":"camel-insensitive"}""")));
        using HttpClient http = Client(handler);

        Payload payload = await EmoteJsonReader.GetRequiredAsync<Payload>(
            http, Path, ProviderId, DisplayName, "global", CancellationToken.None);

        Assert.Equal("camel-insensitive", payload.Name);
        CapturedRequest request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://emotes.test/v1/catalog", request.RequestUri?.AbsoluteUri);
    }

    [Fact]
    public async Task Optional_read_deserializes_a_present_catalog()
    {
        var handler = new StubHttpMessageHandler(
            (_, _) => Task.FromResult(EmoteTestData.Json("""{"name":"present"}""")));
        using HttpClient http = Client(handler);

        Payload? payload = await EmoteJsonReader.GetOptionalAsync<Payload>(
            http, Path, ProviderId, DisplayName, "channel", CancellationToken.None);

        Assert.Equal("present", payload?.Name);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "global")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "channel")]
    [InlineData(HttpStatusCode.Unauthorized, "channel")]
    public async Task Required_read_maps_a_non_success_status_to_an_http_failure(
        HttpStatusCode status, string scope)
    {
        using HttpClient http = Client(Respond(() => new HttpResponseMessage(status)));

        EmoteProviderException error = await Assert.ThrowsAsync<EmoteProviderException>(() =>
            EmoteJsonReader.GetRequiredAsync<Payload>(
                http, Path, ProviderId, DisplayName, scope, CancellationToken.None));

        Assert.Equal(ProviderId, error.ProviderId);
        Assert.Equal((int)status, error.HttpStatus);
        Assert.Equal(CatalogFailureKind.HttpStatus, error.Kind);
        Assert.Equal(
            $"Test Provider {scope} catalog request failed with HTTP {(int)status}.",
            error.Message);
    }

    [Fact]
    public async Task Optional_read_still_maps_a_non_404_failure()
    {
        using HttpClient http = Client(Respond(() =>
            new HttpResponseMessage(HttpStatusCode.BadGateway)));

        EmoteProviderException error = await Assert.ThrowsAsync<EmoteProviderException>(() =>
            EmoteJsonReader.GetOptionalAsync<Payload>(
                http, Path, ProviderId, DisplayName, "channel", CancellationToken.None));

        Assert.Equal(502, error.HttpStatus);
        Assert.Equal("Test Provider channel catalog request failed with HTTP 502.", error.Message);
    }

    [Fact]
    public async Task Required_read_treats_a_404_as_an_http_failure()
    {
        using HttpClient http = Client(Respond(() => EmoteTestData.Json(
            HttpStatusCode.NotFound, """{"message":"not found"}""")));

        EmoteProviderException error = await Assert.ThrowsAsync<EmoteProviderException>(() =>
            EmoteJsonReader.GetRequiredAsync<Payload>(
                http, Path, ProviderId, DisplayName, "global", CancellationToken.None));

        Assert.Equal(ProviderId, error.ProviderId);
        Assert.Equal(404, error.HttpStatus);
        Assert.Equal(CatalogFailureKind.HttpStatus, error.Kind);
        Assert.Equal("Test Provider global catalog request failed with HTTP 404.", error.Message);
    }

    [Fact]
    public async Task Optional_read_returns_null_for_a_404()
    {
        using HttpClient http = Client(Respond(() => EmoteTestData.Json(
            HttpStatusCode.NotFound, """{"message":"not found"}""")));

        Payload? payload = await EmoteJsonReader.GetOptionalAsync<Payload>(
            http, Path, ProviderId, DisplayName, "channel", CancellationToken.None);

        Assert.Null(payload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_declared_length_over_the_cap_fails_before_the_body_is_read(bool optional)
    {
        var content = new DeclaredLengthContent(EmoteCatalogRules.MaxResponseBytes + 1L);
        using HttpClient http = Client(Respond(() =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));

        EmoteProviderException error = await Assert.ThrowsAsync<EmoteProviderException>(() =>
            Read(http, optional, "global"));

        AssertTooLarge(error);
        Assert.False(content.BodyRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_streamed_body_over_the_cap_without_a_declared_length_fails(bool optional)
    {
        using HttpClient http = Client(Respond(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UndeclaredLengthContent(EmoteCatalogRules.MaxResponseBytes + 1),
        }));

        EmoteProviderException error = await Assert.ThrowsAsync<EmoteProviderException>(() =>
            Read(http, optional, "channel"));

        AssertTooLarge(error);
    }

    [Fact]
    public async Task A_streamed_body_at_the_cap_is_accepted()
    {
        const string prefix = """{"name":"edge","padding":" """;
        const string suffix = "\"}";
        string json = prefix +
            new string(' ', EmoteCatalogRules.MaxResponseBytes - prefix.Length - suffix.Length) +
            suffix;
        using HttpClient http = Client(Respond(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UndeclaredLengthContent(System.Text.Encoding.UTF8.GetBytes(json)),
        }));

        Payload payload = await EmoteJsonReader.GetRequiredAsync<Payload>(
            http, Path, ProviderId, DisplayName, "global", CancellationToken.None);

        Assert.Equal("edge", payload.Name);
    }

    [Theory]
    [InlineData(false, "global")]
    [InlineData(true, "channel")]
    public async Task Malformed_json_is_an_invalid_payload(bool optional, string scope)
    {
        using HttpClient http = Client(Respond(() => EmoteTestData.Json("{not json")));

        EmoteProviderException error = await Assert.ThrowsAsync<EmoteProviderException>(() =>
            Read(http, optional, scope));

        AssertInvalidPayload(error, scope);
    }

    [Theory]
    [InlineData(false, "global")]
    [InlineData(true, "channel")]
    public async Task A_literal_json_null_body_is_an_invalid_payload(bool optional, string scope)
    {
        using HttpClient http = Client(Respond(() => EmoteTestData.Json("null")));

        EmoteProviderException error = await Assert.ThrowsAsync<EmoteProviderException>(() =>
            Read(http, optional, scope));

        AssertInvalidPayload(error, scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transport_failure_propagates_unchanged(bool optional)
    {
        var failure = new HttpRequestException("connection refused");
        using HttpClient http = Client(new StubHttpMessageHandler(
            (_, _) => Task.FromException<HttpResponseMessage>(failure)));

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Read(http, optional, "global"));

        Assert.Same(failure, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_propagates_unchanged(bool optional)
    {
        using var cts = new CancellationTokenSource();
        using HttpClient http = Client(new StubHttpMessageHandler(async (_, ct) =>
        {
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return EmoteTestData.Json("{}");
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Read(http, optional, "channel", cts.Token));
    }

    private static async Task<Payload?> Read(
        HttpClient http, bool optional, string scope, CancellationToken ct = default) =>
        optional
            ? await EmoteJsonReader.GetOptionalAsync<Payload>(
                http, Path, ProviderId, DisplayName, scope, ct)
            : await EmoteJsonReader.GetRequiredAsync<Payload>(
                http, Path, ProviderId, DisplayName, scope, ct);

    private static void AssertTooLarge(EmoteProviderException error)
    {
        Assert.Equal(ProviderId, error.ProviderId);
        Assert.Null(error.HttpStatus);
        Assert.Equal(CatalogFailureKind.TooLarge, error.Kind);
        Assert.Equal("Test Provider catalog response exceeded the response size limit.", error.Message);
    }

    private static void AssertInvalidPayload(EmoteProviderException error, string scope)
    {
        Assert.Equal(ProviderId, error.ProviderId);
        Assert.Null(error.HttpStatus);
        Assert.Equal(CatalogFailureKind.InvalidPayload, error.Kind);
        Assert.Equal($"Test Provider returned an invalid {scope} catalog.", error.Message);
    }

    private static StubHttpMessageHandler Respond(Func<HttpResponseMessage> response) =>
        new((_, _) => Task.FromResult(response()));

    private static HttpClient Client(HttpMessageHandler handler) =>
        new(handler, disposeHandler: false) { BaseAddress = new Uri("https://emotes.test/v1/") };

    /// <summary>Declares a length without ever producing a body, to prove the header check.</summary>
    private sealed class DeclaredLengthContent(long declared) : HttpContent
    {
        public bool BodyRead { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            BodyRead = true;
            throw new InvalidOperationException("The body must not be read past an oversized header.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = declared;
            return true;
        }
    }

    /// <summary>A body with no <c>Content-Length</c>, as a chunked response arrives.</summary>
    private sealed class UndeclaredLengthContent(byte[] body) : HttpContent
    {
        public UndeclaredLengthContent(int size)
            : this(Enumerable.Repeat((byte)'x', size).ToArray())
        {
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(body, 0, body.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
