using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Tests.Emotes;

internal sealed record CapturedRequest(
    HttpMethod Method,
    Uri? RequestUri,
    IReadOnlyList<KeyValuePair<string, string>> Headers);

/// <summary>
/// A deterministic HTTP surface for provider tests. Every request is captured before the
/// response factory runs so assertions never observe a disposed message.
/// </summary>
internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    private readonly List<CapturedRequest> _requests = [];

    public IReadOnlyList<CapturedRequest> Requests
    {
        get
        {
            lock (_requests)
                return _requests.ToArray();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = new List<KeyValuePair<string, string>>();
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            foreach (string value in header.Value)
                headers.Add(new(header.Key, value));
        }

        lock (_requests)
            _requests.Add(new(request.Method, request.RequestUri, headers));

        return await respond(request, cancellationToken);
    }
}

internal sealed class EmoteHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) =>
        new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(name switch
            {
                EmoteHttpClients.Bttv => EmoteHttpClients.BttvBaseAddress,
                EmoteHttpClients.SevenTv => EmoteHttpClients.SevenTvBaseAddress,
                EmoteHttpClients.Ffz => EmoteHttpClients.FfzBaseAddress,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(name), name, "The test factory only knows the emote provider clients."),
            }),
        };
}

internal sealed class StubEmoteProvider : IEmoteProvider
{
    private int _globalCalls;
    private int _channelCalls;

    public string Id { get; init; } = "bttv";

    /// <summary>What <see cref="FakeEmoteProviderSettings.For"/> reads to enable this stub.</summary>
    public bool Enabled { get; init; } = true;

    public Func<CancellationToken, Task<IReadOnlyList<EmoteCatalogEntry>>> Global { get; set; } =
        _ => Task.FromResult<IReadOnlyList<EmoteCatalogEntry>>([]);

    public Func<string, CancellationToken, Task<IReadOnlyList<EmoteCatalogEntry>>> Channel
    {
        get;
        set;
    } = (_, _) => Task.FromResult<IReadOnlyList<EmoteCatalogEntry>>([]);

    public int GlobalCalls => Volatile.Read(ref _globalCalls);

    public int ChannelCalls => Volatile.Read(ref _channelCalls);

    public int Calls => GlobalCalls + ChannelCalls;

    public Task<IReadOnlyList<EmoteCatalogEntry>> GetGlobalAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _globalCalls);
        return Global(ct);
    }

    public Task<IReadOnlyList<EmoteCatalogEntry>> GetChannelAsync(
        string channelId, CancellationToken ct)
    {
        Interlocked.Increment(ref _channelCalls);
        return Channel(channelId, ct);
    }

    public EmoteImageSet GetImageSet(EmoteCatalogEntry entry) =>
        new($"https://cdn.test/{entry.Id}/1x.webp",
            $"https://cdn.test/{entry.Id}/1x.webp 1x, " +
            $"https://cdn.test/{entry.Id}/2x.webp 2x, " +
            $"https://cdn.test/{entry.Id}/3x.webp 3x");
}

internal sealed class FakeTwitchUserIdResolver : ITwitchUserIdResolver
{
    private readonly TaskCompletionSource _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _lookups;

    public FakeTwitchUserIdResolver(string? userId = null) => UserId = userId;

    public string? UserId { get; set; }

    public bool Hang { get; set; }

    public Func<string, CancellationToken, Task<string?>>? Resolve { get; set; }

    public int Lookups => Volatile.Read(ref _lookups);

    /// <summary>Completes when the resolver is entered, so a test can advance the fake clock.</summary>
    public Task Started => _started.Task;

    public Task<string?> ResolveAsync(string login, CancellationToken ct)
    {
        Interlocked.Increment(ref _lookups);
        _started.TrySetResult();
        if (Resolve is not null)
            return Resolve(login, ct);

        return Hang ? WaitForeverAsync(ct) : Task.FromResult(UserId);
    }

    private static async Task<string?> WaitForeverAsync(CancellationToken ct)
    {
        await EmoteTestData.NeverAsync(ct);
        return null;
    }
}

internal static class EmoteTestData
{
    /// <summary>
    /// A task that never completes unless cancelled, without a real timer. The test cancels it
    /// through the injected clock or caller token, so tests stay deterministic.
    /// </summary>
    public static async Task NeverAsync(CancellationToken ct) =>
        await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            .Task.WaitAsync(ct);

    public static HttpResponseMessage Json(string json) =>
        new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };

    public static HttpResponseMessage Json(
        System.Net.HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };

    public const string StaticId = "54fa8f1401e468494b85b537";
    public const string AnimatedId = "566ca38765dbbdab32ec0560";

    public static EmoteCatalogEntry Entry(
        string id = StaticId, string code = "KEKW", bool animated = false) =>
        new(id, code, animated);
}

/// <summary>In-memory emote provider app settings; the real store is tested over a database.</summary>
internal sealed class FakeEmoteProviderSettings : IEmoteProviderSettings
{
    private readonly HashSet<string> _enabled = new(StringComparer.Ordinal);

    public event Action? Changed;

    /// <summary>Enables every stub provider whose <see cref="StubEmoteProvider.Enabled"/> is true.</summary>
    public static FakeEmoteProviderSettings For(IEnumerable<IEmoteProvider> providers)
    {
        var settings = new FakeEmoteProviderSettings();
        foreach (IEmoteProvider provider in providers)
        {
            if (provider is not StubEmoteProvider { Enabled: false })
                settings._enabled.Add(provider.Id);
        }

        return settings;
    }

    public bool IsEnabled(string providerId) => _enabled.Contains(providerId);

    public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct)
    {
        if (enabled ? _enabled.Add(providerId) : _enabled.Remove(providerId))
            Changed?.Invoke();

        return Task.CompletedTask;
    }
}
