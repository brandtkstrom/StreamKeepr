using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Media;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Storage;

using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Runtime;

public sealed class ChannelCoordinatorTests
{
    private const string Channel = "streamer";

    [Fact]
    public async Task Live_opens_the_session_and_starts_the_recorder()
    {
        using var context = new Context();
        var started = new TaskCompletionSource<RecorderCall>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        context.Recorder.OnRun = async (call, stopRequested) =>
        {
            WritePart(call.Session, 1);
            await call.PublishAsync(new DvrEvent.PartProducingMedia(
                call.Job, context.Clock.GetUtcNow()));
            started.TrySetResult(call);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stopRequested);
            }
            catch (OperationCanceledException) when (stopRequested.IsCancellationRequested)
            {
            }

            return new PartOutcome(RecorderExitKind.Stopped, "stopped");
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        RecorderCall call = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.Recording);

        // StartRecorder is only reachable after OpenSession records the session.
        Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, CancellationToken.None));
        Assert.Equal(call.Job, snapshot.ActiveJob);

        call.ReportProgress?.Invoke(call.Job, 4096, TimeSpan.FromSeconds(2));
        snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.PartBytes == 4096);
        Assert.Equal(TimeSpan.FromSeconds(2), snapshot.PartMediaTime);

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();

        string index = await File.ReadAllTextAsync(
            Path.Combine(context.SessionDirectory, SessionStore.IndexFileName));
        Assert.Contains("#EXT-X-ENDLIST", index, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Offline_after_a_failed_part_finalizes_the_session()
    {
        using var context = new Context();
        context.Recorder.OnRun = async (call, _) =>
        {
            WritePart(call.Session, 1);
            await call.PublishAsync(new DvrEvent.PartProducingMedia(
                call.Job, context.Clock.GetUtcNow()));
            return new PartOutcome(RecorderExitKind.Exited, "stream ended");
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        _ = await context.Recorder.Started.ReadAsync()
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5));
        await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Offline(), context.Clock.GetUtcNow()));
        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Offline(), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status,
            Channel,
            status => status.State is DvrState.Idle { Finished: not null });
        await context.StopAsync();

        Assert.Equal("stream ended", snapshot.LastDetail);
        string index = await File.ReadAllTextAsync(
            Path.Combine(context.SessionDirectory, SessionStore.IndexFileName));
        Assert.Contains("#EXT-X-ENDLIST", index, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_failure_skips_the_recorder_and_surfaces_the_failure()
    {
        using var context = new Context();
        await File.WriteAllTextAsync(
            Path.Combine(context.Root, Channel), "not a directory");

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);

        Assert.Equal("open failed", snapshot.LastDetail);
        Assert.False(string.IsNullOrEmpty(snapshot.LastError));
        Assert.False(context.Recorder.Started.TryRead(out _));

        await context.StopAsync();
    }

    [Fact]
    public async Task A_session_record_that_cannot_be_written_skips_the_recorder_and_retries()
    {
        using var context = new Context();
        context.Records.WritesFailing = true;

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);
        await context.StopAsync();

        Assert.Equal("open failed", snapshot.LastDetail);
        Assert.False(string.IsNullOrEmpty(snapshot.LastError));
        Assert.False(context.Recorder.Started.TryRead(out _));
        context.Records.WritesFailing = false;
        Assert.Null(await context.Store.TryLoadAsync(context.Scope, CancellationToken.None));
    }

    [Fact]
    public async Task A_metadata_change_that_cannot_be_written_is_logged_and_recording_continues()
    {
        using var context = new Context();
        context.Recorder.OnRun = RecordUntilStopped(context);
        await context.ObserveLiveAsync(context.Clock.GetUtcNow(), viewers: null);
        _ = await context.Recorder.Started.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.Recording { HasMedia: true });

        context.Records.WritesFailing = true;
        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live with { Title = "A new title" }),
            context.Clock.GetUtcNow()));
        await RuntimeTestWait.UntilAsync(
            () => context.Logs.Messages.Any(
                message => message.Contains("metadata failed", StringComparison.OrdinalIgnoreCase)),
            TimeSpan.FromSeconds(5));

        Assert.IsType<DvrState.Recording>(context.Status.Current[Channel].State);
        Assert.False(context.Recorder.Started.TryRead(out _), "the recorder was not restarted");

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();
        context.Records.WritesFailing = false;
        SessionRecord? record = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.Equal("A stream", Assert.Single(record!.Metadata).Title);
    }

    [Fact]
    public async Task Reopen_failure_skips_the_recorder_and_surfaces_the_failure()
    {
        using var context = new Context();
        Session session = Session.For(context.Live, Channel, context.Root);
        // The folder exists but the session has no record, so the reopen cannot be recorded.
        Directory.CreateDirectory(session.Directory);

        await context.Coordinator.PublishAsync(new DvrEvent.SessionRecovered(
            new Resumable(session, 2, Complete: true)));
        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);

        Assert.Equal("open failed", snapshot.LastDetail);
        Assert.False(string.IsNullOrEmpty(snapshot.LastError));
        Assert.False(context.Recorder.Started.TryRead(out _));

        await context.StopAsync();
    }

    [Fact]
    public async Task Retry_timers_use_the_injected_jitter_and_restart_the_recorder()
    {
        using var context = new Context();
        int run = 0;
        var secondStarted = new TaskCompletionSource<RecorderCall>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        context.Recorder.OnRun = async (call, stopRequested) =>
        {
            if (Interlocked.Increment(ref run) == 1)
            {
                return new PartOutcome(RecorderExitKind.Exited, "no media");
            }

            secondStarted.TrySetResult(call);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stopRequested);
            }
            catch (OperationCanceledException) when (stopRequested.IsCancellationRequested)
            {
            }

            return new PartOutcome(RecorderExitKind.Stopped, "stopped");
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);
        Assert.Equal(
            TimeSpan.FromSeconds(2),
            await context.FixedJitter.Applied.WaitAsync(TimeSpan.FromSeconds(5)));

        TimeSpan dueTime;
        do
        {
            dueTime = await context.Clock.CreatedTimers.ReadAsync()
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        while (dueTime != TimeSpan.FromSeconds(1));

        context.Clock.Advance(dueTime);

        RecorderCall second = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, second.Job.Part);

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();
    }

    [Fact]
    public async Task The_queue_accepts_a_thousand_events_and_late_publishes_do_not_throw()
    {
        using var context = new Context();
        await RuntimeTestWait.ForStatusAsync(context.Status, Channel, _ => true);

        int applied = 0;
        context.Status.Changed += () => Interlocked.Increment(ref applied);

        for (int index = 0; index < 1000; index++)
        {
            await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
                new StreamObservation.Unknown("api failure"), context.Clock.GetUtcNow()));
        }

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();

        Assert.Equal(1001, Volatile.Read(ref applied));
        Assert.IsType<DvrState.Paused>(context.Status.Current[Channel].State);

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Unknown("late"), context.Clock.GetUtcNow()));
    }

    [Fact]
    public async Task A_full_disk_skips_the_recorder_and_schedules_a_retry()
    {
        using var context = new Context(
            diskSpace: new FakeDiskSpace(0, DiskGuard.BytesPerGib * 4));

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);

        Assert.Contains("disk", snapshot.LastDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("disk", snapshot.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.False(context.Recorder.Started.TryRead(out _));

        await context.StopAsync();
    }

    [Fact]
    public async Task A_disk_probe_failure_still_publishes_one_exit()
    {
        using var context = new Context(diskSpace: new ThrowingDiskSpace());

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);

        Assert.Contains("disk probe failed", snapshot.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.False(context.Recorder.Started.TryRead(out _));

        await context.StopAsync();
    }

    [Fact]
    public async Task A_recorder_that_throws_before_its_tools_start_publishes_one_failed_exit()
    {
        using var context = new Context();
        context.Recorder.OnRun = (_, _) =>
            throw new IOException("could not create the part directory");

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);

        Assert.Contains("could not create the part directory", snapshot.LastError, StringComparison.Ordinal);
        Assert.Contains("could not create the part directory", snapshot.LastDetail, StringComparison.Ordinal);

        await context.StopAsync();
    }

    [Fact]
    public async Task A_failed_outcome_becomes_the_channel_last_error_and_a_normal_one_does_not()
    {
        using var context = new Context();
        int runs = 0;
        context.Recorder.OnRun = (_, _) => Task.FromResult(Interlocked.Increment(ref runs) == 1
            ? new PartOutcome(RecorderExitKind.Exited, "stream ended")
            : new PartOutcome(RecorderExitKind.Exited, "recorder failed: pipe broke", Failed: true));

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));
        DvrSnapshot first = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.LastDetail == "stream ended");
        Assert.Null(first.LastError);

        await context.Coordinator.PublishAsync(new DvrEvent.RetryTimerElapsed(
            Assert.IsType<DvrState.WaitingToRetry>(first.State).Next));
        DvrSnapshot second = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.LastDetail?.Contains("pipe broke") == true);
        Assert.Contains("pipe broke", second.LastError, StringComparison.Ordinal);

        await context.StopAsync();
    }

    [Fact]
    public async Task A_failed_finalize_is_surfaced_and_leaves_the_session_recoverable()
    {
        using var context = new Context();
        context.Recorder.OnRun = async (call, _) =>
        {
            WritePart(call.Session, 1);
            await call.PublishAsync(new DvrEvent.PartProducingMedia(
                call.Job, context.Clock.GetUtcNow()));
            return new PartOutcome(RecorderExitKind.Exited, "stream ended");
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));
        await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);

        // The atomic index write uses <index>.tmp; a directory there makes it fail.
        Directory.CreateDirectory(
            Path.Combine(context.SessionDirectory, SessionStore.IndexFileName + ".tmp"));

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Offline(), context.Clock.GetUtcNow()));
        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Offline(), context.Clock.GetUtcNow()));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => !string.IsNullOrEmpty(status.LastError));

        Assert.IsType<DvrState.Idle>(snapshot.State);
        SessionRecord? manifest = await context.Store.TryLoadAsync(context.Scope, CancellationToken.None);
        Assert.NotNull(manifest);
        Assert.Equal(SessionStatus.Recording, manifest!.Status);
        Assert.False(File.Exists(
            Path.Combine(context.SessionDirectory, SessionStore.IndexFileName)));
        Assert.Contains(context.Logs.Messages,
            message => message.Contains("finalize failed", StringComparison.OrdinalIgnoreCase));

        await context.StopAsync();
    }

    [Fact]
    public async Task A_stop_request_cancels_a_pending_retry()
    {
        using var context = new Context();
        int runs = 0;
        context.Recorder.OnRun = async (call, _) =>
        {
            Interlocked.Increment(ref runs);
            return new PartOutcome(RecorderExitKind.Exited, "no media");
        };

        string sessionId = Path.GetFileName(context.SessionDirectory);
        var sessionRemoved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        context.Library.Changed += () =>
        {
            if (context.Library.Find(sessionId) is null)
                sessionRemoved.TrySetResult();
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));
        await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);
        await context.FixedJitter.Applied.WaitAsync(TimeSpan.FromSeconds(5));

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());

        // Removing the empty session proves the finalize command ran, which is after the
        // stale retry timer was canceled.
        await sessionRemoved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, context.Clock.ActiveTimers);
        Assert.Equal(1, runs);

        await context.StopAsync();
    }

    [Fact]
    public async Task A_job_that_will_not_stop_faults_the_channel_loop()
    {
        using var context = new Context();
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        context.Recorder.OnRun = async (_, _) =>
        {
            await release.Task;
            return new PartOutcome(RecorderExitKind.Stopped, "released");
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));
        await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.Recording);

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());

        try
        {
            TimeSpan dueTime;
            do
            {
                dueTime = await context.Clock.CreatedTimers.ReadAsync()
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            while (dueTime != context.Recorder.StopBudget);

            context.Clock.Advance(dueTime);

            await Assert.ThrowsAsync<ChannelFatalException>(
                async () => await context.Loop.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_retry_that_cannot_be_scheduled_faults_the_channel_loop()
    {
        using var context = new Context(jitter: new ThrowingRetryJitter());
        context.Recorder.OnRun = (call, _) =>
            Task.FromResult(new PartOutcome(RecorderExitKind.Exited, "no media"));

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        await Assert.ThrowsAsync<ChannelFatalException>(
            async () => await context.Loop.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_retry_with_an_invalid_delay_faults_the_channel_loop()
    {
        using var context = new Context(jitter: new InvalidDelayRetryJitter());
        context.Recorder.OnRun = (call, _) =>
            Task.FromResult(new PartOutcome(RecorderExitKind.Exited, "no media"));

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        await Assert.ThrowsAsync<ChannelFatalException>(
            async () => await context.Loop.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_recording_session_samples_counted_live_observations_at_most_once_a_minute()
    {
        using var context = new Context();
        context.Recorder.OnRun = RecordUntilStopped(context);
        DateTimeOffset first = Context.StartedAt.AddSeconds(60);

        await context.ObserveLiveAsync(first, viewers: 100);
        _ = await context.Recorder.Started.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await context.ObserveLiveAsync(first.AddSeconds(30), viewers: 110);
        await context.ObserveLiveAsync(first.AddSeconds(59.9), viewers: 115);
        await context.ObserveLiveAsync(first.AddSeconds(60), viewers: 120);
        await context.ObserveLiveAsync(first.AddSeconds(90), viewers: 125);
        await context.ObserveLiveAsync(first.AddSeconds(150), viewers: 130);

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();

        Assert.Equal(
            [
                new ViewerSample(60, 100),
                new ViewerSample(120, 120),
                new ViewerSample(210, 130),
            ],
            await context.ReadViewerSamplesAsync());
    }

    [Fact]
    public async Task Unknown_offline_and_uncounted_observations_leave_a_gap_without_samples()
    {
        using var context = new Context();
        context.Recorder.OnRun = RecordUntilStopped(context);
        DateTimeOffset first = Context.StartedAt.AddSeconds(60);

        await context.ObserveLiveAsync(first, viewers: 100);
        _ = await context.Recorder.Started.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Unknown("helix down"), first.AddSeconds(120)));
        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Offline(), first.AddSeconds(180)));
        await context.ObserveLiveAsync(first.AddSeconds(240), viewers: null);
        await context.ObserveLiveAsync(first.AddSeconds(300), viewers: 140);

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();

        Assert.Equal(
            [
                new ViewerSample(60, 100),
                new ViewerSample(360, 140),
            ],
            await context.ReadViewerSamplesAsync());
    }

    [Fact]
    public async Task A_reconnecting_session_keeps_sampling_live_observations()
    {
        using var context = new Context();
        context.Recorder.OnRun = async (call, _) =>
        {
            WritePart(call.Session, 1);
            await call.PublishAsync(new DvrEvent.PartProducingMedia(
                call.Job, context.Clock.GetUtcNow()));
            return new PartOutcome(RecorderExitKind.Exited, "stream ended");
        };
        DateTimeOffset first = Context.StartedAt.AddSeconds(60);

        await context.ObserveLiveAsync(first, viewers: 100);
        _ = await context.Recorder.Started.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.WaitingToRetry);
        await context.ObserveLiveAsync(first.AddSeconds(60), viewers: 90);

        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();

        Assert.Equal(
            [
                new ViewerSample(60, 100),
                new ViewerSample(120, 90),
            ],
            await context.ReadViewerSamplesAsync());
    }

    [Fact]
    public async Task A_viewer_sample_write_failure_logs_a_warning_and_keeps_recording()
    {
        using var context = new Context();
        context.Recorder.OnRun = RecordUntilStopped(context);
        DateTimeOffset first = Context.StartedAt.AddSeconds(60);

        // A trigger fails only viewer-sample inserts, so the session itself still opens.
        await using (RecordStoreDbContext db = context.Records.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER FailViewerSamples BEFORE INSERT ON ViewerSamples "
                + "BEGIN SELECT RAISE(ABORT, 'viewer samples unavailable (simulated)'); END;");
        }

        await context.ObserveLiveAsync(first, viewers: 100);
        _ = await context.Recorder.Started.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        DvrSnapshot snapshot = await RuntimeTestWait.ForStatusAsync(
            context.Status, Channel, status => status.State is DvrState.Recording { HasMedia: true });
        await context.Coordinator.PublishAsync(new DvrEvent.StopRequested());
        await context.StopAsync();

        Assert.Null(snapshot.LastError);
        Assert.Single(
            context.Logs.Messages,
            message => message.Contains("viewer sample", StringComparison.Ordinal));
    }


    [Fact]
    public async Task An_unverified_shutdown_faults_the_channel_and_never_starts_another_writer()
    {
        using var context = new Context();
        var first = new TaskCompletionSource<RecorderCall>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        DateTime captured = new(2026, 11, 10, 16, 30, 0, DateTimeKind.Utc);
        int runs = 0;

        context.Recorder.OnRun = async (call, _) =>
        {
            Interlocked.Increment(ref runs);
            first.TrySetResult(call);
            WritePart(call.Session, 1);
            await call.PublishAsync(new DvrEvent.PartProducingMedia(
                call.Job, context.Clock.GetUtcNow()));
            var shutdown = new UnverifiedShutdown(
                "streamlink", 4321, captured, ProcessStop.TimedOut, TaskPending: true, "PID 4321 is still alive");
            return new PartOutcome(
                RecorderExitKind.Killed, shutdown.ToString(), Failed: true, Fault: shutdown);
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        RecorderCall call = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = await context.Recorder.Started.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<ChannelFatalException>(
            async () => await context.Loop.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(1, Volatile.Read(ref runs));
        Assert.Equal(call.Job, context.Coordinator.ActiveJobId);
        Assert.False(context.Recorder.Started.TryRead(out _));

        DvrSnapshot snapshot = context.Status.Current[Channel];
        Assert.Contains("4321", snapshot.LastError, StringComparison.Ordinal);
        Assert.Contains("streamlink", snapshot.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unverified_shutdown_faults_even_when_the_reducer_enters_cooling_down()
    {
        using var context = new Context(failuresBeforeCooldown: 1);
        DateTime captured = new(2026, 11, 10, 16, 30, 0, DateTimeKind.Utc);
        int runs = 0;

        context.Recorder.OnRun = async (call, _) =>
        {
            Interlocked.Increment(ref runs);
            WritePart(call.Session, 1);
            await call.PublishAsync(new DvrEvent.PartProducingMedia(
                call.Job, context.Clock.GetUtcNow()));
            var shutdown = new UnverifiedShutdown(
                "ffmpeg", 4322, captured, ProcessStop.Unverified, TaskPending: false, "PID 4322 is still alive");
            return new PartOutcome(
                RecorderExitKind.Killed, shutdown.ToString(), Failed: true, Fault: shutdown);
        };

        await context.Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
            new StreamObservation.Live(context.Live), context.Clock.GetUtcNow()));

        await Assert.ThrowsAsync<ChannelFatalException>(
            async () => await context.Loop.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(1, Volatile.Read(ref runs));
        Assert.False(context.FixedJitter.Applied.IsCompleted);
        Assert.Contains("4322", context.Status.Current[Channel].LastError, StringComparison.Ordinal);
    }

    private static Func<RecorderCall, CancellationToken, Task<PartOutcome>> RecordUntilStopped(Context context) =>
        async (call, stopRequested) =>
        {
            WritePart(call.Session, 1);
            await call.PublishAsync(new DvrEvent.PartProducingMedia(
                call.Job, context.Clock.GetUtcNow()));

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stopRequested);
            }
            catch (OperationCanceledException) when (stopRequested.IsCancellationRequested)
            {
            }

            return new PartOutcome(RecorderExitKind.Stopped, "stopped");
        };

    private static void WritePart(Session session, int part)
    {
        Directory.CreateDirectory(session.Directory);
        File.WriteAllText(
            Path.Combine(session.Directory, $"p{part:D3}.m3u8"),
            $"#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:2\n"
            + $"#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:EVENT\n"
            + $"#EXT-X-INDEPENDENT-SEGMENTS\n"
            + $"#EXT-X-MAP:URI=\"init_{part:D3}.mp4\"\n#EXTINF:2.0,\n"
            + $"p{part:D3}_00000.m4s\n");
        File.WriteAllBytes(Path.Combine(session.Directory, $"init_{part:D3}.mp4"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(session.Directory, $"p{part:D3}_00000.m4s"), [4, 5, 6]);
    }

    private sealed class Context : IDisposable
    {
        public static readonly DateTimeOffset StartedAt =
            new(2026, 11, 10, 16, 30, 0, TimeSpan.Zero);

        /// <summary>The session this channel records into, for the store's path-addressed calls.</summary>
        public SessionScope Scope => SessionScope.For(Session.For(Live, Channel, Root));

        public Context(
            IRetryJitter? jitter = null,
            IDiskSpace? diskSpace = null,
            int failuresBeforeCooldown = 3)
        {
            Root = Path.Combine(
                Path.GetTempPath(), "streamkeepr-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);

            Library = new RecordingLibrary(Clock, NullLogger<RecordingLibrary>.Instance);
            Records = new FailableRecordContexts(
                TestRecordStore.ContextsIn(Root), TestRecordStore.DatabasePathIn(Root));
            Store = new SessionStore(
                Options.Create(new RecorderOptions { SegmentSeconds = 2 }),
                Options.Create(new StorageOptions { RecordingsRoot = Root }),
                Records,
                Library,
                Clock,
                NullLogger<SessionStore>.Instance, TestRetry.Immediate);

            IDiskSpace disk = diskSpace
                ?? new FakeDiskSpace(DiskGuard.BytesPerGib * 2, DiskGuard.BytesPerGib * 4);
            var diskGuard = new DiskGuard(
                Options.Create(new StorageOptions { RecordingsRoot = Root, MinFreeGb = 1 }),
                disk);
            IRetryJitter coordinatorJitter = jitter ?? FixedJitter;
            Loggers = LoggerFactory.Create(builder => builder.AddProvider(Logs));

            Coordinator = new ChannelCoordinator(
                Channel,
                new DvrSettings(
                    Root,
                    Channel,
                    MaxRetries: 3,
                    RetryBase: TimeSpan.FromSeconds(2),
                    RetryMax: TimeSpan.FromSeconds(10),
                    FailuresBeforeCooldown: failuresBeforeCooldown,
                    Cooldown: TimeSpan.FromMinutes(1),
                    HealthyPart: TimeSpan.FromSeconds(30)),
                new DvrState.Idle(),
                Recorder,
                Store,
                diskGuard,
                Status,
                coordinatorJitter,
                Clock,
                Loggers.CreateLogger($"StreamKeepr.Channel.{Channel}"));

            Loop = Coordinator.RunAsync(Cts.Token);
        }

        public string Root { get; }

        public TrackingTimeProvider Clock { get; } = new(StartedAt.AddMinutes(1));

        public RecordingLibrary Library { get; }

        public SessionStore Store { get; }

        /// <summary>The store's record contexts; set <c>WritesFailing</c> to fail record writes.</summary>
        public FailableRecordContexts Records { get; }

        public DvrStatus Status { get; } = new();

        public FakeRecorder Recorder { get; } = new();

        public FixedRetryJitter FixedJitter { get; } = new(TimeSpan.FromSeconds(1));

        public ListLoggerProvider Logs { get; } = new();

        private ILoggerFactory Loggers { get; }

        public ChannelCoordinator Coordinator { get; }

        public CancellationTokenSource Cts { get; } = new();

        public Task Loop { get; }

        public LiveStream Live { get; } =
            new("123456789", "A stream", "Just Chatting", StartedAt, null);

        public string SessionDirectory =>
            Path.Combine(Root, Channel, $"20261110T163000Z_{Live.StreamId}");

        public ValueTask ObserveLiveAsync(DateTimeOffset at, int? viewers) =>
            Coordinator.PublishAsync(new DvrEvent.StreamStatusObserved(
                new StreamObservation.Live(Live with { ViewerCount = viewers }), at));

        public Task<IReadOnlyList<ViewerSample>> ReadViewerSamplesAsync() =>
            ViewerSamples.ReadAsync(Records, Path.GetFileName(SessionDirectory), CancellationToken.None);

        public async Task StopAsync()
        {
            Coordinator.Complete();
            await Loop.WaitAsync(TimeSpan.FromSeconds(5));
            Cts.Cancel();
        }

        public void Dispose()
        {
            Cts.Cancel();
            try
            {
                Loop.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }
            catch (OperationCanceledException)
            {
            }

            Cts.Dispose();
            Loggers.Dispose();
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
