using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// One watched channel with its persisted pause, Twitch profile fields, and Kept flag (ADR-0018:
/// a Kept channel keeps every one of its sessions).
/// </summary>
public sealed record ChannelEntry(
    string Login,
    bool Paused = false,
    string? UserId = null,
    string? DisplayName = null,
    string? AvatarUrl = null,
    bool Kept = false);

/// <summary>
/// The watched-channel list, held in the record store's <c>Channels</c> table (ADR-0014). Writes
/// are serialized and each is one transaction. <c>Twitch:Channels</c> seeds the list once: the
/// seed is recorded in the same transaction as its rows, so a list the user emptied stays empty.
/// </summary>
public sealed class ChannelStore(
    IOptions<TwitchOptions> twitch,
    IDbContextFactory<RecordStoreDbContext> records,
    RecordStoreState recordStore,
    RecordingLibrary library,
    ILogger<ChannelStore> logger)
{
    /// <summary>The <see cref="AppliedSeedRow"/> name for the <c>Twitch:Channels</c> seed.</summary>
    public const string SeedName = "channels";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<ChannelEntry> _snapshot = Array.Empty<ChannelEntry>();
    private bool _loaded;

    public event Action? Changed;

    /// <summary>Raised only when a login or Twitch user ID is added or removed.</summary>
    public event Action? SubscriptionsChanged;

    public IReadOnlyList<ChannelEntry> Snapshot => _snapshot;

    /// <summary>
    /// Reads the stored list, first applying the configuration seed if it has never been applied.
    /// The seed is normalized and de-duplicated; an invalid seed or stored row throws.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        recordStore.EnsurePrepared();

        await _gate.WaitAsync(ct);
        try
        {
            IReadOnlyList<ChannelEntry> stored = await ReadAsync(ct);
            if (await IsSeededAsync(ct))
            {
                _snapshot = stored;
                _loaded = true;
                return;
            }

            string[] seeds = twitch.Value.Channels
                .Select(Normalize)
                .ToArray();

            string? invalidSeed = seeds.FirstOrDefault(login => !IsValid(login));
            if (invalidSeed is not null)
            {
                throw new InvalidDataException(
                    $"{TwitchOptions.SectionName}:{nameof(TwitchOptions.Channels)} contains " +
                    $"an invalid Twitch login '{invalidSeed}'.");
            }

            ChannelEntry[] seeded =
            [
                .. stored,
                .. seeds
                    .Distinct(StringComparer.Ordinal)
                    .Where(login => stored.All(entry => entry.Login != login))
                    .Select(login => new ChannelEntry(login)),
            ];

            await SaveAsync(seeded, ct, markSeeded: true);
            _loaded = true;
            logger.LogInformation(
                "Seeded the channel list with {Count} channels from {Section}.",
                seeded.Length - stored.Count,
                $"{TwitchOptions.SectionName}:{nameof(TwitchOptions.Channels)}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Adds a channel if absent; adding an existing login is a no-op.</summary>
    public Task<ChannelEntry> AddAsync(string login, CancellationToken ct) =>
        AddAsync(new ChannelEntry(Normalize(login)), ct);

    /// <summary>Adds a channel with its resolved profile if absent.</summary>
    public async Task<ChannelEntry> AddAsync(ChannelEntry entry, CancellationToken ct)
    {
        string login = Normalize(entry.Login);
        if (!IsValid(login))
            throw new ArgumentException($"'{login}' is not a valid Twitch login.", nameof(login));
        if (!IsValidUserId(entry.UserId))
            throw new ArgumentException("A Twitch user ID must be numeric.", nameof(entry));

        entry = entry with { Login = login };
        IReadOnlyList<ChannelEntry> snapshot = await UpdateAsync(
            list => list.Any(existing => existing.Login == login)
                ? list
                : [.. list, entry],
            ct);

        return snapshot.First(existing => existing.Login == login);
    }

    /// <summary>
    /// Removes <paramref name="login"/> from the watched list. When the channel is Kept, all of its
    /// unkept sessions (open and complete) are stamped individually Kept in the same explicit
    /// record-store transaction (ADR-0018), and in-memory <see cref="RecordingLibrary"/> entries
    /// are refreshed before publishing the new snapshot and raising <see cref="Changed"/>. Removing
    /// an unkept channel leaves session rows untouched; an unknown login is a no-op.
    /// </summary>
    public Task RemoveAsync(string login, CancellationToken ct)
    {
        login = Normalize(login);
        return UpdateAsync(
            list => list.Where(entry => entry.Login != login),
            ct,
            stampRemovedKeptChannel: login);
    }

    public Task SetPausedAsync(string login, bool paused, CancellationToken ct)
    {
        login = Normalize(login);
        return UpdateAsync(
            list => list.Select(entry => entry.Login == login
                ? entry with { Paused = paused }
                : entry),
            ct);
    }

    /// <summary>
    /// True while <paramref name="login"/> is a watched, Kept channel; a channel that is not
    /// watched is never Kept (ADR-0018).
    /// </summary>
    public bool IsKept(string login) =>
        _snapshot.Any(entry => entry.Kept && string.Equals(entry.Login, login, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when <paramref name="session"/> is effectively kept — individually kept or owned by a
    /// watched, Kept channel (ADR-0018). The single authoritative check for retention, channel
    /// stats, and library projections.
    /// </summary>
    public bool IsKept(RecordingSummary session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return KeptState(session).IsKept;
    }

    /// <summary>
    /// Returns whether <paramref name="session"/> is effectively kept and whether that comes from
    /// its channel, evaluated from one channel-snapshot lookup (ADR-0018).
    /// </summary>
    public (bool IsKept, bool KeptByChannel) KeptState(RecordingSummary session)
    {
        ArgumentNullException.ThrowIfNull(session);
        bool keptByChannel = IsKept(session.Channel);
        return (session.IsKept || keptByChannel, keptByChannel);
    }

    /// <summary>Marks the channel Kept, or gives its sessions their own state back. A no-op for an unknown login.</summary>
    public Task SetKeptAsync(string login, bool kept, CancellationToken ct)
    {
        login = Normalize(login);
        return UpdateAsync(
            list => list.Select(entry => entry.Login == login
                ? entry with { Kept = kept }
                : entry),
            ct);
    }

    /// <summary>Stores the Helix profile; a user-ID change restarts EventSub subscriptions.</summary>
    public Task SetProfileAsync(
        string login,
        string userId,
        string displayName,
        string? avatarUrl,
        CancellationToken ct)
    {
        login = Normalize(login);
        if (!IsValid(login))
            throw new ArgumentException($"'{login}' is not a valid Twitch login.", nameof(login));
        if (string.IsNullOrWhiteSpace(userId) || !IsValidUserId(userId))
            throw new ArgumentException("A Twitch user ID must be numeric.", nameof(userId));
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        return UpdateAsync(
            list => list.Select(entry => entry.Login == login
                ? entry with
                {
                    UserId = userId,
                    DisplayName = displayName,
                    AvatarUrl = avatarUrl,
                }
                : entry),
            ct);
    }

    private async Task<IReadOnlyList<ChannelEntry>> UpdateAsync(
        Func<IReadOnlyList<ChannelEntry>, IEnumerable<ChannelEntry>> change,
        CancellationToken ct,
        string? stampRemovedKeptChannel = null)
    {
        IReadOnlyList<ChannelEntry> next;
        bool subscriptionsChanged;

        await _gate.WaitAsync(ct);
        try
        {
            if (!_loaded)
            {
                throw new InvalidOperationException(
                    "ChannelStore.LoadAsync must be called before modifying channels.");
            }

            IReadOnlyList<ChannelEntry> before = _snapshot;
            ChannelEntry[] after = change(before).ToArray();

            if (before.SequenceEqual(after))
                return before;

            string? stampChannel = stampRemovedKeptChannel is not null &&
                before.Any(entry => entry.Kept && entry.Login == stampRemovedKeptChannel)
                ? stampRemovedKeptChannel
                : null;
            subscriptionsChanged = !SubscriptionKeys(before).SetEquals(SubscriptionKeys(after));
            await SaveAsync(after, ct, markSeeded: false, stampKeptChannel: stampChannel);
            next = _snapshot;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
        if (subscriptionsChanged)
            SubscriptionsChanged?.Invoke();

        return next;
    }

    private async Task<IReadOnlyList<ChannelEntry>> ReadAsync(CancellationToken ct)
    {
        await using RecordStoreDbContext db = await records.CreateDbContextAsync(ct);
        List<ChannelRow> rows = await db.Channels
            .AsNoTracking()
            .OrderBy(row => row.Position)
            .ToListAsync(ct);

        var entries = new ChannelEntry[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            ChannelRow row = rows[i];

            // Only this store writes the table, so a bad row means the file was edited or damaged.
            if (!IsValid(row.Login) || row.Login != Normalize(row.Login) || !IsValidUserId(row.UserId))
            {
                throw new InvalidDataException(
                    $"The record store's channel list contains an invalid row for login '{row.Login}'.");
            }

            entries[i] = new ChannelEntry(row.Login, row.Paused, row.UserId, row.DisplayName, row.AvatarUrl, row.Kept);
        }

        return Array.AsReadOnly(entries);
    }

    private async Task<bool> IsSeededAsync(CancellationToken ct)
    {
        await using RecordStoreDbContext db = await records.CreateDbContextAsync(ct);
        return await db.AppliedSeeds.AnyAsync(seed => seed.Name == SeedName, ct);
    }

    /// <summary>
    /// Writes the whole list in one transaction: rows not in it are deleted, the rest are
    /// inserted or updated, and each row's position is its index so the order round-trips.
    /// <paramref name="markSeeded"/> records the seed in that same transaction.
    /// </summary>
    private async Task SaveAsync(
        IReadOnlyList<ChannelEntry> list,
        CancellationToken ct,
        bool markSeeded,
        string? stampKeptChannel = null)
    {
        await using RecordStoreDbContext db = await records.CreateDbContextAsync(ct);
        await using IDbContextTransaction? transaction = stampKeptChannel is not null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        if (stampKeptChannel is not null)
        {
            await db.Sessions
                .Where(session =>
                    EF.Functions.Collate(session.Channel, "NOCASE") == stampKeptChannel &&
                    !session.IsKept)
                .ExecuteUpdateAsync(set => set.SetProperty(session => session.IsKept, true), ct);
        }

        if (markSeeded)
            db.AppliedSeeds.Add(new AppliedSeedRow { Name = SeedName });

        Dictionary<string, ChannelRow> rows = await db.Channels
            .ToDictionaryAsync(row => row.Login, StringComparer.Ordinal, ct);

        var kept = new HashSet<string>(list.Select(entry => entry.Login), StringComparer.Ordinal);
        db.Channels.RemoveRange(rows.Values.Where(row => !kept.Contains(row.Login)));

        for (int position = 0; position < list.Count; position++)
        {
            ChannelEntry entry = list[position];
            if (!rows.TryGetValue(entry.Login, out ChannelRow? row))
            {
                row = new ChannelRow { Login = entry.Login };
                db.Channels.Add(row);
            }

            row.Position = position;
            row.Paused = entry.Paused;
            row.UserId = entry.UserId;
            row.DisplayName = entry.DisplayName;
            row.AvatarUrl = entry.AvatarUrl;
            row.Kept = entry.Kept;
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
            StampLibraryEntries(stampKeptChannel!);
        }

        _snapshot = Array.AsReadOnly(list.ToArray());
    }

    private void StampLibraryEntries(string channel)
    {
        foreach (RecordingSummary summary in library.All)
        {
            if (!summary.IsKept &&
                string.Equals(summary.Channel, channel, StringComparison.OrdinalIgnoreCase))
            {
                library.Upsert(summary with { IsKept = true });
            }
        }
    }

    private static HashSet<(string Login, string? UserId)> SubscriptionKeys(
        IEnumerable<ChannelEntry> list) =>
        [.. list.Select(entry => (entry.Login, entry.UserId))];

    private static bool IsValidUserId(string? userId) =>
        userId is null
        || (userId.Length is >= 1 and <= 20 && userId.All(char.IsAsciiDigit));

    private static string Normalize(string? login) => TwitchLogin.Normalize(login);

    private static bool IsValid(string login) => TwitchLogin.IsValid(login);
}
