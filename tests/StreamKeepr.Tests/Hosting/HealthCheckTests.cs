using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Hosting;
using StreamKeepr.Tests.Records;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Infrastructure.Twitch;
using StreamKeepr.Tests.Storage;

namespace StreamKeepr.Tests.Hosting;

public sealed class HealthCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "streamkeepr-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(
        new DateTimeOffset(2026, 11, 10, 16, 30, 0, TimeSpan.Zero));

    public HealthCheckTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Healthy_with_no_channels_and_a_recent_poll()
    {
        DvrHealthCheck check = CreateDvrCheck(out _);

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Stale_poll_uses_the_short_budget_without_push()
    {
        DvrHealthCheck check = CreateDvrCheck(out FakeTimeProvider clock);

        clock.Advance(TimeSpan.FromSeconds(91));
        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("poller", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Full_push_coverage_uses_the_long_poll_budget()
    {
        DvrHealthCheck check = CreateDvrCheck(out FakeTimeProvider clock, pushConnected: true);

        clock.Advance(TimeSpan.FromSeconds(899));
        HealthCheckResult healthy = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, healthy.Status);

        clock.Advance(TimeSpan.FromSeconds(2));
        HealthCheckResult stale = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, stale.Status);
    }

    [Fact]
    public async Task A_stuck_channel_loop_is_unhealthy()
    {
        DvrHealthCheck check = CreateDvrCheck(
            out FakeTimeProvider clock, out DvrStatus status, out PollSchedule schedule);
        status.Applied("streamer", null, new DvrState.Idle(), clock.GetUtcNow());

        clock.Advance(TimeSpan.FromSeconds(91));
        schedule.Polled();
        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("Channel loop", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_recording_without_media_progress_is_unhealthy()
    {
        DvrHealthCheck check = CreateDvrCheck(
            out FakeTimeProvider clock, out DvrStatus status, out PollSchedule schedule);
        var job = new JobId("session", 1);
        var session = new Session(
            "20261110T163000Z_1", "streamer", "1", clock.GetUtcNow(), "/tmp/session");
        var recording = new DvrState.Recording(
            session,
            job,
            new LiveStream("1", "Title", "Game", clock.GetUtcNow(), null),
            Attempt: 0,
            HasMedia: true,
            Streak: 0,
            FirstMediaAt: clock.GetUtcNow());

        status.Applied("streamer", null, recording, clock.GetUtcNow());
        status.ReportProgress("streamer", job, 100, TimeSpan.FromSeconds(1), clock.GetUtcNow());

        clock.Advance(TimeSpan.FromSeconds(241));
        schedule.Polled();
        status.Applied("streamer", null, recording, clock.GetUtcNow());
        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("media progress", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_recording_that_never_produced_media_is_unhealthy()
    {
        DvrHealthCheck check = CreateDvrCheck(
            out FakeTimeProvider clock, out DvrStatus status, out PollSchedule schedule);
        var job = new JobId("session", 1);
        var session = new Session(
            "20261110T163000Z_1", "streamer", "1", clock.GetUtcNow(), "/tmp/session");
        var recording = new DvrState.Recording(
            session,
            job,
            new LiveStream("1", "Title", "Game", clock.GetUtcNow(), null),
            Attempt: 0,
            HasMedia: false,
            Streak: 0);

        status.Applied("streamer", null, recording, clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(241));
        schedule.Polled();
        status.Applied("streamer", null, recording, clock.GetUtcNow());

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("media progress", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Retrying_or_unknown_is_degraded()
    {
        DvrHealthCheck check = CreateDvrCheck(out FakeTimeProvider clock, out DvrStatus status);
        status.Applied(
            "streamer",
            new DvrEvent.StreamStatusObserved(new StreamObservation.Unknown("outage"), clock.GetUtcNow()),
            new DvrState.WaitingToRetry(
                new Session("20261110T163000Z_1", "streamer", "1", clock.GetUtcNow(), "/tmp/session"),
                new JobId("session", 2),
                new LiveStream("1", "Title", "Game", clock.GetUtcNow(), null),
                Attempt: 1,
                Streak: 1),
            clock.GetUtcNow());

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task Cooling_down_is_degraded()
    {
        DvrHealthCheck check = CreateDvrCheck(out FakeTimeProvider clock, out DvrStatus status);
        status.Applied(
            "streamer",
            null,
            new DvrState.CoolingDown(
                clock.GetUtcNow().AddMinutes(1), Resume: null, "failed"),
            clock.GetUtcNow());

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task Unknown_observation_alone_is_degraded()
    {
        DvrHealthCheck check = CreateDvrCheck(out FakeTimeProvider clock, out DvrStatus status);
        status.Applied(
            "streamer",
            new DvrEvent.StreamStatusObserved(
                new StreamObservation.Unknown("outage"), clock.GetUtcNow()),
            new DvrState.Idle(),
            clock.GetUtcNow());

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task Disk_check_uses_minimum_and_double_minimum()
    {
        var storage = Options.Create(new StorageOptions
        {
            RecordingsRoot = _root,
            MinFreeGb = 5,
        });
        const long gib = DiskGuard.BytesPerGib;

        var unhealthy = new DiskSpaceHealthCheck(
            new DiskGuard(storage, new FixedDiskSpace(4 * gib, 10 * gib)));
        var degraded = new DiskSpaceHealthCheck(
            new DiskGuard(storage, new FixedDiskSpace(6 * gib, 10 * gib)));
        var healthy = new DiskSpaceHealthCheck(
            new DiskGuard(storage, new FixedDiskSpace(10 * gib, 20 * gib)));

        Assert.Equal(HealthStatus.Unhealthy, (await unhealthy.CheckHealthAsync(
            new HealthCheckContext())).Status);
        Assert.Equal(HealthStatus.Degraded, (await degraded.CheckHealthAsync(
            new HealthCheckContext())).Status);
        Assert.Equal(HealthStatus.Healthy, (await healthy.CheckHealthAsync(
            new HealthCheckContext())).Status);

        var boundary = new DiskSpaceHealthCheck(
            new DiskGuard(storage, new FixedDiskSpace(5 * gib, 10 * gib)));
        Assert.Equal(HealthStatus.Degraded, (await boundary.CheckHealthAsync(
            new HealthCheckContext())).Status);
        var exactlyDouble = new DiskSpaceHealthCheck(
            new DiskGuard(storage, new FixedDiskSpace(10 * gib, 20 * gib)));
        Assert.Equal(HealthStatus.Healthy, (await exactlyDouble.CheckHealthAsync(
            new HealthCheckContext())).Status);
    }

    [Fact]
    public async Task Disk_check_judges_the_database_volume_against_its_own_minimum()
    {
        const long gib = DiskGuard.BytesPerGib;
        string data = Path.Combine(_root, "data");
        var storage = Options.Create(new StorageOptions
        {
            RecordingsRoot = Path.Combine(_root, "recordings"),
            MinFreeGb = 5,
            DatabasePath = Path.Combine(data, StorageOptions.DatabaseFileName),
            DatabaseMinFreeGb = 2,
        });

        async Task<HealthCheckResult> CheckAsync(long databaseFree)
        {
            var disk = new VolumeDiskSpace()
                .Volume(storage.Value.RecordingsRoot, 50 * gib, 100 * gib)
                .Volume(data, databaseFree, 10 * gib);
            return await new DiskSpaceHealthCheck(new DiskGuard(storage, disk))
                .CheckHealthAsync(new HealthCheckContext());
        }

        HealthCheckResult full = await CheckAsync(2 * gib - 1);
        Assert.Equal(HealthStatus.Unhealthy, full.Status);
        Assert.Contains("data volume below 2 GB", full.Description, StringComparison.Ordinal);
        Assert.Contains("2 GB", full.Description, StringComparison.Ordinal);

        HealthCheckResult low = await CheckAsync(4 * gib - 1);
        Assert.Equal(HealthStatus.Degraded, low.Status);
        Assert.Contains("for the data volume", low.Description, StringComparison.Ordinal);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(4 * gib)).Status);
    }

    [Fact]
    public async Task Disk_check_reports_both_volumes_when_healthy()
    {
        const long gib = DiskGuard.BytesPerGib;
        string data = Path.Combine(_root, "data");
        var storage = Options.Create(new StorageOptions
        {
            RecordingsRoot = Path.Combine(_root, "recordings"),
            MinFreeGb = 5,
            DatabasePath = Path.Combine(data, StorageOptions.DatabaseFileName),
            DatabaseMinFreeGb = 1,
        });
        var disk = new VolumeDiskSpace()
            .Volume(storage.Value.RecordingsRoot, 50 * gib, 100 * gib)
            .Volume(data, 7 * gib, 10 * gib);

        HealthCheckResult result = await new DiskSpaceHealthCheck(new DiskGuard(storage, disk))
            .CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("50 GB", result.Description, StringComparison.Ordinal);
        Assert.Contains("7 GB", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Library_check_waits_for_recovery()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        var check = new LibraryLoadedHealthCheck(library);

        Assert.Equal(HealthStatus.Unhealthy, (await check.CheckHealthAsync(
            new HealthCheckContext())).Status);

        library.MarkLoaded();
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(
            new HealthCheckContext())).Status);
    }

    [Fact]
    public async Task Record_store_check_is_unhealthy_without_a_database_and_healthy_once_migrated()
    {
        using var records = new TestRecordStore();
        var check = new RecordStoreHealthCheck(records.Contexts);

        Assert.Equal(HealthStatus.Unhealthy, (await check.CheckHealthAsync(
            new HealthCheckContext())).Status);
        Assert.False(File.Exists(records.DatabasePath), "the check must never create the database");

        await records.StartAsync();

        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(
            new HealthCheckContext())).Status);
    }

    [Fact]
    public async Task Record_store_check_is_unhealthy_with_pending_migrations()
    {
        using var records = new TestRecordStore();
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                         $"Data Source={records.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Unmigrated (Id INTEGER);";
            await command.ExecuteNonQueryAsync();
        }

        HealthCheckResult result = await new RecordStoreHealthCheck(records.Contexts)
            .CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("pending", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Readiness_fails_when_the_record_store_is_gone_but_liveness_does_not()
    {
        using var factory = new StreamKeeprAppFactory(
            configureTestServices: services => services.AddSingleton<IDiskSpace>(
                new FixedDiskSpace(10 * DiskGuard.BytesPerGib, 20 * DiskGuard.BytesPerGib)));
        using var client = factory.CreateClient();
        string database = TestRecordStore.DatabasePathIn(factory.RecordingsRoot);
        using (HttpResponseMessage before = await client.GetAsync("/health/ready"))
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        foreach (string file in new[] { database, database + "-wal", database + "-shm" })
            File.Delete(file);

        using HttpResponseMessage live = await client.GetAsync("/health/live");
        using HttpResponseMessage ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
    }

    [Fact]
    public async Task Host_exposes_live_and_ready_endpoints()
    {
        using var factory = new StreamKeeprAppFactory(
            new Dictionary<string, string?>
            {
                [$"{StorageOptions.SectionName}:MinFreeGb"] = "1",
            },
            configureTestServices: services => services.AddSingleton<IDiskSpace>(
                new FixedDiskSpace(10 * DiskGuard.BytesPerGib, 20 * DiskGuard.BytesPerGib)));
        using var client = factory.CreateClient();

        using HttpResponseMessage live = await client.GetAsync("/health/live");
        using HttpResponseMessage ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }

    private DvrHealthCheck CreateDvrCheck(out FakeTimeProvider clock) =>
        CreateDvrCheckImplementation(out clock, out _, out _, pushConnected: false);

    private DvrHealthCheck CreateDvrCheck(
        out FakeTimeProvider clock, bool pushConnected = false) =>
        CreateDvrCheckImplementation(out clock, out _, out _, pushConnected);

    private DvrHealthCheck CreateDvrCheck(
        out FakeTimeProvider clock, out DvrStatus status) =>
        CreateDvrCheckImplementation(out clock, out status, out _, pushConnected: false);

    private DvrHealthCheck CreateDvrCheck(
        out FakeTimeProvider clock, out DvrStatus status, out PollSchedule schedule) =>
        CreateDvrCheckImplementation(out clock, out status, out schedule, pushConnected: false);

    private sealed class FixedDiskSpace(long freeBytes, long totalBytes) : IDiskSpace
    {
        public long AvailableFreeSpace(string path) => freeBytes;

        public long TotalSize(string path) => totalBytes;
    }

    private DvrHealthCheck CreateDvrCheckImplementation(
        out FakeTimeProvider clock,
        out DvrStatus status,
        out PollSchedule schedule,
        bool pushConnected)
    {
        clock = _clock;
        status = new DvrStatus();
        schedule = new PollSchedule(clock);
        schedule.SetPushStatus(pushConnected ? PushStatus.AllConnected : PushStatus.PollingOnly);

        return new DvrHealthCheck(
            status,
            schedule,
            Options.Create(new TwitchOptions()),
            Options.Create(new RecorderOptions { StallTimeoutSeconds = 120 }),
            clock);
    }
}
