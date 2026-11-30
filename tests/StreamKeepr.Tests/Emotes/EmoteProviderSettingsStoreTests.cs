using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Emotes;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Emotes;

public sealed class EmoteProviderSettingsStoreTests : IDisposable
{
    private static readonly string[] AllProviders = ["bttv", "7tv", "ffz"];

    private readonly TestRecordStore _records = new();

    public void Dispose() => _records.Dispose();

    private static ChatEmoteOptions Seeds(bool bttv = false, bool sevenTv = false, bool ffz = false) =>
        new()
        {
            Bttv = new EmoteProviderOptions { Enabled = bttv },
            SevenTv = new EmoteProviderOptions { Enabled = sevenTv },
            Ffz = new EmoteProviderOptions { Enabled = ffz },
        };

    [Fact]
    public async Task A_fresh_database_is_seeded_from_config_and_a_restart_with_other_config_changes_nothing()
    {
        EmoteProviderSettingsStore first =
            await _records.LoadEmoteSettingsAsync(Seeds(bttv: true), AllProviders);

        Assert.True(first.IsEnabled("bttv"));
        Assert.False(first.IsEnabled("7tv"));
        Assert.False(first.IsEnabled("ffz"));

        EmoteProviderSettingsStore restarted =
            await _records.LoadEmoteSettingsAsync(Seeds(sevenTv: true, ffz: true), AllProviders);

        Assert.True(restarted.IsEnabled("bttv"));
        Assert.False(restarted.IsEnabled("7tv"));
        Assert.False(restarted.IsEnabled("ffz"));
    }

    [Fact]
    public async Task A_deleted_row_is_the_only_one_seeded_again()
    {
        await _records.LoadEmoteSettingsAsync(Seeds(bttv: true), AllProviders);
        await using (RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync())
        {
            // Simulates a provider added in a later release: no row yet.
            await db.EmoteProviderSettings.Where(row => row.ProviderId == "ffz").ExecuteDeleteAsync();
        }

        EmoteProviderSettingsStore restarted =
            await _records.LoadEmoteSettingsAsync(Seeds(bttv: false, ffz: true), AllProviders);

        Assert.True(restarted.IsEnabled("bttv"));
        Assert.True(restarted.IsEnabled("ffz"));
    }

    [Fact]
    public async Task Only_registered_providers_are_seeded()
    {
        // The Mock profile registers one provider; the others get no row until an admin sets one.
        EmoteProviderSettingsStore store =
            await _records.LoadEmoteSettingsAsync(Seeds(bttv: true, sevenTv: true), "bttv");

        await using RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync();
        Assert.Equal(["bttv"], await db.EmoteProviderSettings.Select(row => row.ProviderId).ToArrayAsync());
        Assert.False(store.IsEnabled("7tv"));
    }

    [Fact]
    public async Task A_change_is_stored_survives_a_restart_and_is_announced_once()
    {
        EmoteProviderSettingsStore store =
            await _records.LoadEmoteSettingsAsync(Seeds(bttv: true), AllProviders);
        int changes = 0;
        store.Changed += () => changes++;

        await store.SetEnabledAsync("7tv", true, CancellationToken.None);
        await store.SetEnabledAsync("7tv", true, CancellationToken.None);
        await store.SetEnabledAsync("bttv", false, CancellationToken.None);

        Assert.Equal(2, changes);
        EmoteProviderSettingsStore restarted =
            await _records.LoadEmoteSettingsAsync(Seeds(bttv: true), AllProviders);
        Assert.False(restarted.IsEnabled("bttv"));
        Assert.True(restarted.IsEnabled("7tv"));
    }

    [Fact]
    public async Task An_unknown_provider_cannot_be_written()
    {
        EmoteProviderSettingsStore store = await _records.LoadEmoteSettingsAsync(Seeds(), AllProviders);

        await Assert.ThrowsAsync<ArgumentException>(
            () => store.SetEnabledAsync("nope", true, CancellationToken.None));

        await using RecordStoreDbContext db = await _records.Contexts.CreateDbContextAsync();
        Assert.DoesNotContain(db.EmoteProviderSettings, row => row.ProviderId == "nope");
    }

    [Fact]
    public void An_old_config_with_the_removed_animated_key_still_binds()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Chat:Emotes:Animated"] = "true",
                ["Chat:Emotes:Bttv:Enabled"] = "true",
            })
            .Build();

        ChatOptions options = configuration.GetSection("Chat").Get<ChatOptions>()!;

        Assert.True(options.Emotes.SeedEnabled("bttv"));
    }
}
