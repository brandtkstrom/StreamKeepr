using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StreamKeepr.Configuration;
using StreamKeepr.Hosting;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Infrastructure.Twitch.Chat;
using StreamKeepr.Tests.Runtime;

namespace StreamKeepr.Tests.Hosting;

/// <summary>
/// ADR-0014's clean break, end to end: a recordings root left by a file-store version is started
/// by the real host, and nothing in it is read, imported, changed, or deleted.
/// </summary>
public sealed class NoLegacyImportHostTests : IDisposable
{
    private const string LegacySessionId = "20250101T000000Z_1";
    private const string SeededChannel = "seeded";

    private readonly TempDirectory _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task A_file_store_install_starts_empty_and_its_files_and_folders_are_left_as_they_were()
    {
        Dictionary<string, byte[]> legacy = PlantLegacyInstall(_root.Path);

        using (var factory = new StreamKeeprAppFactory(
                   new Dictionary<string, string?>
                   {
                       [$"{TwitchOptions.SectionName}:Channels:0"] = SeededChannel,
                       [$"{StorageOptions.SectionName}:MinFreeGb"] = "1",
                   },
                   recordingsRoot: _root.Path,
                   configureTestServices: services =>
                       services.AddSingleton<IStreamPoller>(new ScriptedStreamPoller())))
        {
            using HttpClient client = factory.CreateClient();
            IServiceProvider services = factory.Services;

            Assert.Empty(services.GetRequiredService<RecordingLibrary>().All);
            Assert.Equal(
                [SeededChannel],
                services.GetRequiredService<ChannelStore>().Snapshot.Select(entry => entry.Login));
            Assert.Null(await services.GetRequiredService<IAdminTokenStore>().GetAsync(CancellationToken.None));
            Assert.Null(services.GetRequiredService<IViewingStore>().ResumePosition(Viewer.SignedOut, LegacySessionId));

            await using (RecordStoreDbContext db = await services
                             .GetRequiredService<IDbContextFactory<RecordStoreDbContext>>()
                             .CreateDbContextAsync())
            {
                Assert.Empty(await db.Sessions.ToListAsync());
                Assert.Empty(await db.ChatSessions.ToListAsync());
                Assert.Empty(await db.ResumePositions.ToListAsync());
            }

            CapturedLogEntry ignored = Assert.Single(
                factory.Logs.Entries,
                entry => entry.Message.Contains("never imported", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Warning, ignored.Level);
            Assert.Contains("1 session folder with a session.json or chat/", ignored.Message, StringComparison.Ordinal);
        }

        // After a clean stop too: startup recovery, chat capture and shutdown left them alone.
        foreach ((string path, byte[] hash) in legacy)
            Assert.Equal(hash, Hash(path));
    }

    [Fact]
    public void The_record_store_stops_after_every_service_that_writes_to_it()
    {
        // Hosted services stop in reverse registration order, so the record store's shutdown
        // checkpoint runs only once session, chat and progress writers have flushed.
        using var factory = new StreamKeeprAppFactory(
            new Dictionary<string, string?> { [$"{StorageOptions.SectionName}:MinFreeGb"] = "1" },
            recordingsRoot: _root.Path);
        using HttpClient client = factory.CreateClient();

        Type[] order = [.. factory.Services.GetServices<IHostedService>().Select(service => service.GetType())];
        int records = Array.IndexOf(order, typeof(RecordStoreStartup));

        Assert.True(records >= 0);
        foreach (Type writer in new[] { typeof(ViewingStore), typeof(DvrSupervisor), typeof(ChatCaptureService) })
            Assert.True(Array.IndexOf(order, writer) > records, $"{writer.Name} must stop before the record store");
    }

    /// <summary>Every file a file-store install kept, with its content hash.</summary>
    private static Dictionary<string, byte[]> PlantLegacyInstall(string root)
    {
        string appData = AppDataPaths.AppDataDirectory(root);
        string session = Path.Combine(root, "legacychan", LegacySessionId);
        var files = new Dictionary<string, string>
        {
            [Path.Combine(appData, LegacyAppDataFiles.Channels)] = """[{"login":"legacychan"}]""",
            [Path.Combine(appData, LegacyAppDataFiles.Progress)] = $$"""{"{{LegacySessionId}}":42}""",
            [Path.Combine(appData, LegacyAppDataFiles.AdminTokens)] = "ciphertext",
            [Path.Combine(appData, LegacyAppDataFiles.EventSubConduit)] = """{"conduitId":"c1"}""",
            [Path.Combine(session, "session.json")] =
                $$"""{"id":"{{LegacySessionId}}","channel":"legacychan","status":"Complete"}""",
            [Path.Combine(session, "index.m3u8")] =
                "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6.0,\np001_00001.m4s\n#EXT-X-ENDLIST\n",
            [Path.Combine(session, "p001.m3u8")] =
                "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6.0,\np001_00001.m4s\n#EXT-X-ENDLIST\n",
            [Path.Combine(session, "p001_00001.m4s")] = "media",
            [Path.Combine(session, "chat", "20250101T00.jsonl")] = """{"id":"m1","text":"hello"}""",
        };

        foreach ((string path, string content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        return files.Keys.ToDictionary(path => path, Hash);
    }

    private static byte[] Hash(string path) => SHA256.HashData(File.ReadAllBytes(path));
}
