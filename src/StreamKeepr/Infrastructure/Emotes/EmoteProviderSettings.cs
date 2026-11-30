using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Emotes;

/// <summary>One third-party emote provider the app knows, for the settings UI.</summary>
public sealed record KnownEmoteProvider(string Id, string Name);

/// <summary>
/// The third-party emote providers' app settings (ADR-0011 addendum): whether each is an enabled
/// provider. Stored in the record store, authoritative after the first start, and app-wide.
/// </summary>
public interface IEmoteProviderSettings
{
    /// <summary>The providers the settings UI lists, in precedence order.</summary>
    static IReadOnlyList<KnownEmoteProvider> Known { get; } =
    [
        new(BttvEmoteProvider.ProviderId, BttvEmoteProvider.DisplayName),
        new(SevenTvEmoteProvider.ProviderId, SevenTvEmoteProvider.DisplayName),
        new(FfzEmoteProvider.ProviderId, FfzEmoteProvider.DisplayName),
    ];

    /// <summary>Raised after a stored flag changes, so an open pane can fetch its emotes again.</summary>
    event Action? Changed;

    /// <summary>False for a provider with no stored flag.</summary>
    bool IsEnabled(string providerId);

    /// <summary>Stores the flag for a <see cref="Known"/> provider. Callers authorize first.</summary>
    Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct);
}

/// <summary>
/// Holds the flags in memory and mirrors them to the <c>EmoteProviderSettings</c> table. At
/// startup every registered provider without a row gets one, written once from its
/// <c>Chat:Emotes:*:Enabled</c> switch; existing rows are never overwritten and the switch is
/// not read again for that provider. Seeding is per provider, so one added later is seeded on
/// the first start after the upgrade.
/// </summary>
internal sealed class EmoteProviderSettingsStore(
    IDbContextFactory<RecordStoreDbContext> records,
    RecordStoreState recordStore,
    IEnumerable<IEmoteProvider> providers,
    IOptions<ChatOptions> options,
    ILogger<EmoteProviderSettingsStore> logger) : IEmoteProviderSettings, IHostedService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyDictionary<string, bool> _flags =
        new Dictionary<string, bool>(StringComparer.Ordinal);

    public event Action? Changed;

    public bool IsEnabled(string providerId) =>
        _flags.TryGetValue(providerId, out bool enabled) && enabled;

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => LoadAsync(cancellationToken);

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Reads the stored flags after seeding the providers that have none.</summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        recordStore.EnsurePrepared();

        await _gate.WaitAsync(ct);
        try
        {
            await using RecordStoreDbContext db = await records.CreateDbContextAsync(ct);
            Dictionary<string, EmoteProviderSettingRow> rows = await db.EmoteProviderSettings
                .ToDictionaryAsync(row => row.ProviderId, StringComparer.Ordinal, ct);

            foreach (string id in providers.Select(provider => provider.Id).Distinct(StringComparer.Ordinal))
            {
                if (rows.ContainsKey(id))
                    continue;

                bool seed = options.Value.Emotes.SeedEnabled(id);
                var row = new EmoteProviderSettingRow { ProviderId = id, Enabled = seed };
                db.EmoteProviderSettings.Add(row);
                rows[id] = row;
                logger.LogInformation(
                    "Seeded emote provider {ProviderId} as {State} from {Section}.",
                    id,
                    seed ? "enabled" : "disabled",
                    $"{ChatOptions.SectionName}:Emotes");
            }

            await db.SaveChangesAsync(ct);
            _flags = rows.ToDictionary(pair => pair.Key, pair => pair.Value.Enabled, StringComparer.Ordinal);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct)
    {
        if (IEmoteProviderSettings.Known.All(known => known.Id != providerId))
            throw new ArgumentException($"'{providerId}' is not a known emote provider.", nameof(providerId));

        bool changed;
        await _gate.WaitAsync(ct);
        try
        {
            await using RecordStoreDbContext db = await records.CreateDbContextAsync(ct);
            EmoteProviderSettingRow? row = await db.EmoteProviderSettings
                .FirstOrDefaultAsync(setting => setting.ProviderId == providerId, ct);
            changed = row is null || row.Enabled != enabled;
            if (row is null)
                db.EmoteProviderSettings.Add(new EmoteProviderSettingRow { ProviderId = providerId, Enabled = enabled });
            else
                row.Enabled = enabled;

            await db.SaveChangesAsync(ct);
            _flags = new Dictionary<string, bool>(_flags, StringComparer.Ordinal) { [providerId] = enabled };
        }
        finally
        {
            _gate.Release();
        }

        if (changed)
            Changed?.Invoke();
    }
}
