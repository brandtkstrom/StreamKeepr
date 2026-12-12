using System.IO.Pipelines;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Infrastructure.Telemetry;

namespace StreamKeepr.Infrastructure.Media;

/// <summary>
/// Runs Streamlink and FFmpeg for exactly one part of one session. The job publishes
/// <see cref="DvrEvent.PartProducingMedia"/> at most once and returns one
/// <see cref="PartOutcome"/> on every path, including an unverified shutdown and an unexpected
/// error after the tools started.
/// </summary>
public sealed class RecorderJob(
    IOptions<RecorderOptions> options,
    TimeProvider clock,
    ILogger<RecorderJob> logger,
    StreamKeeprTelemetry telemetry,
    SessionStore? sessions = null) : IRecorder
{
    private const int StderrCapacity = 20;

    private readonly IRecorderProcessRunner _processRunner = new CliWrapProcessRunner();
    private readonly Func<int?, DateTime?, ProcessIdentity> _identityProbe =
        ProcessIdentityInspector.Inspect;
    private readonly Func<string, int, long> _partBytesScan = PartFiles.TotalBytes;
    private readonly Func<Session, int, DateTimeOffset, int, CancellationToken, Task>? _appendAdBreak =
        sessions is not null ? sessions.AppendAdBreakAsync : null;

    /// <summary>
    /// Test seam: production uses the CliWrap runner, the real process table, and a full scan of
    /// the part's files. Tests substitute them so an unverified stop or an unreadable part size is
    /// deterministic without long-lived processes.
    /// </summary>
    internal RecorderJob(
        IOptions<RecorderOptions> options,
        TimeProvider clock,
        ILogger<RecorderJob> logger,
        StreamKeeprTelemetry telemetry,
        IRecorderProcessRunner processRunner,
        Func<int?, DateTime?, ProcessIdentity>? identityProbe = null,
        Func<string, int, long>? partBytesScan = null,
        Func<Session, int, DateTimeOffset, int, CancellationToken, Task>? appendAdBreak = null)
        : this(options, clock, logger, telemetry)
    {
        _processRunner = processRunner;
        if (identityProbe is not null)
            _identityProbe = identityProbe;
        if (partBytesScan is not null)
            _partBytesScan = partBytesScan;
        if (appendAdBreak is not null)
            _appendAdBreak = appendAdBreak;
    }

    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ForceStopTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Headroom over the waits, so the guard never races a stop still inside them.</summary>
    private static readonly TimeSpan StopBudgetMargin = TimeSpan.FromSeconds(5);

    public TimeSpan StopBudget => StopBudgetFor(options.Value);

    /// <summary>
    /// The longest a requested stop may take: Streamlink's graceful and force waits, FFmpeg's
    /// finalize wait and its own graceful and force waits, plus a margin. 35 s with the default
    /// 10 s finalize and 40 s at the 15 s cap.
    /// </summary>
    internal static TimeSpan StopBudgetFor(RecorderOptions recorder)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        TimeSpan streamlink = GracefulStopTimeout + ForceStopTimeout;
        TimeSpan ffmpeg = TimeSpan.FromSeconds(recorder.FinalizeTimeoutSeconds)
            + GracefulStopTimeout
            + ForceStopTimeout;
        return streamlink + ffmpeg + StopBudgetMargin;
    }

    /// <summary>
    /// Records the job's part into <see cref="Session.Directory"/>. A part that already has any
    /// file is never overwritten; the job returns an outcome without starting either process.
    /// A requested <paramref name="stopRequested"/> runs the bounded shutdown and reports
    /// <see cref="RecorderExitKind.Stopped"/> unless a force path was needed.
    /// </summary>
    public async Task<PartOutcome> RunAsync(
        Session session,
        JobId job,
        Func<DvrEvent, CancellationToken, ValueTask> publish,
        CancellationToken stopRequested = default,
        Action<JobId, long, TimeSpan>? reportProgress = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(publish);

        RecorderOptions recorder = options.Value;

        // One bounded scope per job, so every recorder line (including raw tool output) can be
        // correlated by channel, session, and job. It ends with the job; never hold it longer.
        using IDisposable? scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["Channel"] = session.Channel,
            ["SessionId"] = session.Id,
            ["Job"] = job.ToString(),
        });

        Directory.CreateDirectory(session.Directory);

        if (PartFiles.Exists(session.Directory, job.Part))
        {
            return new PartOutcome(
                RecorderExitKind.Exited,
                $"part {job.Part:D3} already exists; refusing to overwrite");
        }

        if (stopRequested.IsCancellationRequested)
            return new PartOutcome(RecorderExitKind.Stopped, "stop requested before start");

        // FFmpeg's HLS muxer does not create folders. The audio-only rendition is best effort
        // (ADR-0023): without its folder, FFmpeg drops that output and the part still records.
        // A leftover rendition of this part from an earlier run is cleared rather than refusing the
        // part, so it can never mix into this run's audio-only playlist.
        try
        {
            Directory.CreateDirectory(PartFiles.AudioDirectory(session.Directory));
            PartFiles.DeleteAudioOnly(session.Directory, job.Part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                ex, "Could not create the audio-only folder; part {Part:D3} records without it", job.Part);
        }

        var tail = new StderrTail(StderrCapacity);
        var parser = new FfmpegProgressParser();
        var byteTracker = new PartByteTracker(session.Directory, job.Part);
        int producing = 0;
        long lastMediaAdvanceTicks = clock.GetUtcNow().UtcTicks;
        long adGraceUntilTicks = 0;

        // Tool output may echo the subscriber token or carry line breaks and terminal controls;
        // redact and escape it before it reaches the tail, the detail, or any log.
        string ForLog(string line) => ProcessOutput.ForLog(line, recorder.TwitchUserOAuthToken);

        long startedAt = clock.GetTimestamp();
        logger.LogInformation(
            "Recorder {Job} started part {Part} for {Channel}",
            job,
            job.Part,
            session.Channel);

        // The bounded pipe is the backpressure boundary between the two tools: Streamlink
        // pauses at 4 MiB and resumes when FFmpeg has consumed back down to 2 MiB.
        Pipe pipe = RecorderPipe.Create();

        using var ffmpegGraceful = new CancellationTokenSource();
        using var ffmpegForce = new CancellationTokenSource();
        using var streamlinkGraceful = new CancellationTokenSource();
        using var streamlinkForce = new CancellationTokenSource();

        async ValueTask OnFfmpegStdout(string line)
        {
            if (parser.Feed(line) is not { } sample)
                return;

            // total_size is N/A for the HLS muxer. The tracker reads the part playlist
            // incrementally, so a progress sample never enumerates the part directory.
            long bytes = byteTracker.Sample();
            logger.LogDebug(
                "Recorder {Job} progress: {Bytes} bytes, media {MediaTime}",
                job,
                bytes,
                sample.MediaTime);
            reportProgress?.Invoke(job, bytes, sample.MediaTime);

            if (!sample.Advanced)
                return;

            DateTimeOffset advancedAt = clock.GetUtcNow();
            Interlocked.Exchange(ref lastMediaAdvanceTicks, advancedAt.UtcTicks);
            if (Interlocked.Exchange(ref producing, 1) == 0)
            {
                await publish(
                    new DvrEvent.PartProducingMedia(job, advancedAt),
                    CancellationToken.None);
            }
        }

        void OnFfmpegStderr(string line)
        {
            string safe = ForLog(line);
            tail.Add("ffmpeg", safe);
            logger.LogDebug("[ffmpeg {Job}] {Line}", job, safe);
        }

        void OnStreamlinkStderr(string line)
        {
            string safe = ForLog(line);

            // Streamlink announces skipped ads before it starves FFmpeg of media. Extend the
            // grace window before logging so a later stall check observes the new deadline, and
            // record the break asynchronously so reading Streamlink output never blocks.
            DateTimeOffset now = clock.GetUtcNow();
            if (StreamlinkAdBreak.TryParse(line, now, out int announcedSeconds, out DateTimeOffset graceUntil))
            {
                long candidate = graceUntil.UtcTicks;
                long current = Interlocked.Read(ref adGraceUntilTicks);
                while (candidate > current)
                {
                    long seen = Interlocked.CompareExchange(
                        ref adGraceUntilTicks, candidate, current);
                    if (seen == current)
                        break;
                    current = seen;
                }

                if (_appendAdBreak is { } append && announcedSeconds > 0)
                    _ = RecordAdBreakAsync(append, session, job.Part, now, announcedSeconds);
            }

            tail.Add("streamlink", safe);
            logger.LogDebug("[streamlink {Job}] {Line}", job, safe);
        }

        var ffmpegLaunch = new ToolLaunch(
            "ffmpeg",
            recorder.FfmpegPath,
            FfmpegArgs.ForPart(job.Part, recorder.SegmentSeconds),
            session.Directory,
            StandardInput: pipe.Reader.AsStream());
        var streamlinkLaunch = new ToolLaunch(
            "streamlink",
            recorder.StreamlinkPath,
            StreamlinkArgs.For(session.Channel, recorder),
            session.Directory,
            StandardOutput: pipe.Writer.AsStream());

        RunningProcess ffmpeg = _processRunner.Start(
            ffmpegLaunch, OnFfmpegStdout, OnFfmpegStderr, ffmpegForce.Token, ffmpegGraceful.Token);
        RunningProcess streamlink = _processRunner.Start(
            streamlinkLaunch,
            onStdoutLine: null,
            OnStreamlinkStderr,
            streamlinkForce.Token,
            streamlinkGraceful.Token);
        Task<ProcessOutcome> ffmpegTask = ffmpeg.Completion;
        Task<ProcessOutcome> streamlinkTask = streamlink.Completion;

        // Both tools are running from here on: every later failure, including in this setup, must
        // still stop and verify them, finalize the part, and report it.
        var stopSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchdog = new CancellationTokenSource();
        CancellationTokenRegistration stopRegistration = default;
        Task watchdogTask = Task.CompletedTask;

        // Assigned once the first task completes; the initial value names an earlier failure.
        string reason = "recorder failed before a tool ended";
        bool forcedKill = false;
        bool finalizeTimedOut = false;
        bool stalledEnd = false;
        ProcessStop streamlinkStop = ProcessStop.AlreadyStopped;
        ProcessStop ffmpegStop = ProcessStop.AlreadyStopped;
        UnverifiedShutdown? fault = null;
        Exception? unexpected = null;

        // Records one tool's stop: a forced stop counts as a force kill, and the first
        // unverified stop is the part's fault.
        ProcessStop Record(ToolStop stop)
        {
            forcedKill |= stop.Stop == ProcessStop.Forced;
            fault ??= stop.Fault;
            return stop.Stop;
        }

        // One authoritative scan for telemetry, the finish log, and their equality. A metadata
        // error must never fail the recorder; the size is then unknown, never a guessed number.
        long? ScanPartBytes()
        {
            try
            {
                return _partBytesScan(session.Directory, job.Part);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not read the part size; the tracked total was {TrackedBytes} bytes.",
                    byteTracker.Total);
                return null;
            }
        }

        string AppendTailAndRedact(string text)
        {
            string stderr = tail.ToString();
            if (stderr.Length > 0)
                text = $"{text}; {stderr}";

            // Diagnostic text can include a tool exception message; redact once more at the
            // boundary so the subscriber token can never leak through the detail or the log.
            return ProcessOutput.Redact(text, recorder.TwitchUserOAuthToken);
        }

        // Every path on which the tools ran ends here, including an unverified shutdown, so the
        // part is always counted and its finish is always logged.
        void ReportPart(RecorderExitKind kind, bool stall, bool forceKill, long? bytes, string detail)
        {
            telemetry.PartExited(kind, clock.GetElapsedTime(startedAt), bytes);
            if (stall)
                telemetry.Stall();
            if (forceKill)
                telemetry.ForceKill();

            // Bytes are what the part left on disk: zero when an empty part was removed, null
            // when the size could not be read. Only the log copy of the detail is escaped.
            double elapsedMs = clock.GetElapsedTime(startedAt).TotalMilliseconds;
            logger.LogInformation(
                "Recorder {Job} finished ({Kind}) after {ElapsedMs:F0} ms with {Bytes} bytes: {Detail}",
                job,
                kind,
                elapsedMs,
                bytes,
                ProcessOutput.Sanitize(detail));
        }

        try
        {
            stopRegistration = stopRequested.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(),
                stopSignal);
            watchdogTask = WatchForStallAsync(
                () => Math.Max(
                    Interlocked.Read(ref lastMediaAdvanceTicks),
                    Interlocked.Read(ref adGraceUntilTicks)),
                TimeSpan.FromSeconds(recorder.StallTimeoutSeconds),
                stalled,
                watchdog.Token);

            // A failed watchdog ends the wait too: without it no stall could ever be detected.
            Task first = await Task.WhenAny(
                streamlinkTask, ffmpegTask, stopSignal.Task, stalled.Task, watchdogTask);
            if (first == watchdogTask)
            {
                // The watchdog only returns before cancellation after a stall; a fault throws here.
                await watchdogTask;
                first = stalled.Task;
            }

            stalledEnd = first == stalled.Task;
            reason = first == streamlinkTask ? "streamlink exited"
                : first == ffmpegTask ? "ffmpeg exited first"
                : stalledEnd ? $"stall: no new media for {recorder.StallTimeoutSeconds} s"
                : "stop requested";

            // Contract order: release the reader before stopping Streamlink when FFmpeg is
            // already gone, so Streamlink cannot block forever on a full pipe.
            bool readerCompleted = false;
            if (ffmpegTask.IsCompleted)
            {
                await pipe.Reader.CompleteAsync();
                readerCompleted = true;
            }

            // Stop Streamlink with one graceful signal, then force-kill. Never signal the
            // process group and never use stdin EOF to stop it.
            if (!streamlinkTask.IsCompleted)
            {
                streamlinkStop = Record(await StopAsync(
                    "streamlink", streamlink, streamlinkGraceful, streamlinkForce));
            }

            // After an unverified Streamlink stop, FFmpeg is force-cancelled below instead of
            // being finalized: the previous writer may still be running.
            if (fault is null)
            {
                // Only now deliver EOF: it is FFmpeg's graceful finish.
                await pipe.Writer.CompleteAsync();

                if (!ffmpegTask.IsCompleted
                    && !await CompletesWithinAsync(
                        ffmpegTask, TimeSpan.FromSeconds(recorder.FinalizeTimeoutSeconds)))
                {
                    reason = $"{reason}; ffmpeg did not finalize";
                    finalizeTimedOut = true;
                    ffmpegStop = Record(await StopAsync(
                        "ffmpeg", ffmpeg, ffmpegGraceful, ffmpegForce));
                }

                if (!readerCompleted)
                    await pipe.Reader.CompleteAsync();
            }
        }
        catch (Exception ex)
        {
            // An unexpected error must not skip verification, finalize, or the report: force
            // both tools and verify each stop exactly as the bounded shutdown would.
            unexpected = ex;
            logger.LogError(ex, "Recorder {Job} failed; force-stopping both tools", job);
            if (!streamlinkTask.IsCompleted)
                streamlinkStop = Record(await ForceStopAsync("streamlink", streamlink, streamlinkForce));
            if (!ffmpegTask.IsCompleted)
                ffmpegStop = Record(await ForceStopAsync("ffmpeg", ffmpeg, ffmpegForce));
        }
        finally
        {
            stopRegistration.Dispose();
            await watchdog.CancelAsync();
            await watchdogTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        // A watchdog that failed after the wait above ended is reported here, never rethrown.
        if (watchdogTask.Exception is { } watchdogError && unexpected is null)
        {
            logger.LogError(watchdogError, "Recorder {Job} stall watchdog failed", job);
            unexpected = watchdogError.InnerException ?? watchdogError;
        }

        if (unexpected is not null)
            reason = $"{reason}; recorder failed: {unexpected.Message}";

        if (fault is not null)
        {
            // The writer may still be alive: force-cancel whatever is left and never delete part
            // files. The coordinator publishes the Killed exit and stops the host.
            await streamlinkForce.CancelAsync();
            await ffmpegForce.CancelAsync();
            string faultDetail = AppendTailAndRedact($"{reason}; {fault}");
            long? faultBytes = ScanPartBytes();
            ReportPart(RecorderExitKind.Killed, stalledEnd, forceKill: true, faultBytes, faultDetail);
            return new PartOutcome(
                RecorderExitKind.Killed,
                faultDetail,
                faultBytes,
                clock.GetElapsedTime(startedAt),
                Fault: fault);
        }

        // The watchdog and force-kill paths beat a requested stop; an escalated finalize did not
        // end on its own, so it is reported as killed rather than as a self exit.
        RecorderExitKind kind = forcedKill || finalizeTimedOut || stalledEnd
            ? RecorderExitKind.Killed
            : stopRequested.IsCancellationRequested
                ? RecorderExitKind.Stopped
                : RecorderExitKind.Exited;

        bool failed = unexpected is not null;
        try
        {
            if (PartFiles.HasSegments(session.Directory, job.Part)
                && Interlocked.Exchange(ref producing, 1) == 0)
            {
                // A very short part may produce only its final progress block, or no progress.
                await publish(
                    new DvrEvent.PartProducingMedia(job, clock.GetUtcNow()),
                    CancellationToken.None);
            }

            if (Volatile.Read(ref producing) == 0)
                PartFiles.Delete(session.Directory, job.Part);
        }
        catch (Exception ex)
        {
            // Both tools are stopped and verified; a failed media check, publish, or cleanup only
            // fails the part. It never skips the report.
            logger.LogError(ex, "Recorder {Job} could not finalize its part files", job);
            reason = $"{reason}; finalize failed: {ex.Message}";
            failed = true;
        }

        long? bytes = ScanPartBytes();

        // The detail is display text, and a newline in it is harmless.
        string detail = AppendTailAndRedact(
            $"{reason}; streamlink {Describe(streamlink, streamlinkStop)}, "
            + $"ffmpeg {Describe(ffmpeg, ffmpegStop)}");

        ReportPart(kind, stalledEnd, forcedKill || finalizeTimedOut, bytes, detail);
        return new PartOutcome(kind, detail, bytes, clock.GetElapsedTime(startedAt), Failed: failed);
    }

    /// <summary>
    /// Polls every five seconds and completes <paramref name="stalled"/> when neither fresh media
    /// nor an advertised ad-break grace window has moved the activity deadline forward.
    /// </summary>
    private async Task WatchForStallAsync(
        Func<long> lastActivityTicks,
        TimeSpan timeout,
        TaskCompletionSource stalled,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(WatchdogInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                long idleTicks = clock.GetUtcNow().UtcTicks - lastActivityTicks();
                if (idleTicks > timeout.Ticks)
                {
                    stalled.TrySetResult();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The job ended on its own; the watchdog is no longer needed.
        }
    }

    /// <summary>
    /// Stops one process within the bounded graceful then force-kill budget. CliWrap's graceful
    /// token signals the single child PID; it never signals the process group.
    /// </summary>
    private async Task<ToolStop> StopAsync(
        string tool,
        RunningProcess process,
        CancellationTokenSource gracefulStop,
        CancellationTokenSource forceKill)
    {
        if (process.Completion.IsCompleted)
            return new ToolStop(ProcessStop.AlreadyStopped, null);

        await gracefulStop.CancelAsync();
        if (await CompletesWithinAsync(process.Completion, GracefulStopTimeout))
            return new ToolStop(ProcessStop.Graceful, null);

        return await ForceStopAsync(tool, process, forceKill);
    }

    /// <summary>
    /// Force-kills one process and verifies it. A force kill is accepted only when the captured
    /// PID is gone or was reused; a pending task or an unreadable identity is an unverified
    /// shutdown, because a descendant may still be writing.
    /// </summary>
    private async Task<ToolStop> ForceStopAsync(
        string tool,
        RunningProcess process,
        CancellationTokenSource forceKill)
    {
        await forceKill.CancelAsync();
        if (!await CompletesWithinAsync(process.Completion, ForceStopTimeout))
        {
            ProcessIdentity observed = Probe(tool, process);
            return new ToolStop(
                ProcessStop.TimedOut,
                Unverified(tool, process, ProcessStop.TimedOut, taskPending: true, observed));
        }

        ProcessIdentity identity = Probe(tool, process);
        return identity.IsVerifiedGone
            ? new ToolStop(ProcessStop.Forced, null)
            : new ToolStop(
                ProcessStop.Unverified,
                Unverified(tool, process, ProcessStop.Unverified, taskPending: false, identity));
    }

    /// <summary>
    /// Reads the captured PID's identity. A probe that throws proves nothing, so it is an
    /// unknown identity and the stop fails closed.
    /// </summary>
    private ProcessIdentity Probe(string tool, RunningProcess process)
    {
        try
        {
            return _identityProbe(process.ProcessId, process.StartTime);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not read the {Tool} process identity; treating its stop as unverified.",
                tool);
            return new ProcessIdentity(
                ProcessIdentityKind.Unknown,
                process.ProcessId,
                process.StartTime,
                ObservedStartTime: null,
                $"identity could not be read: {ex.Message}");
        }
    }

    /// <summary>How one tool stopped, and the unverified shutdown when it could not be proven.</summary>
    private readonly record struct ToolStop(ProcessStop Stop, UnverifiedShutdown? Fault);

    private static UnverifiedShutdown Unverified(
        string tool,
        RunningProcess process,
        ProcessStop stop,
        bool taskPending,
        ProcessIdentity observed) =>
        new(tool, process.ProcessId, process.StartTime, stop, taskPending, observed.Detail);

    private async Task<bool> CompletesWithinAsync(Task task, TimeSpan timeout)
    {
        if (task.IsCompleted)
            return true;

        return await Task.WhenAny(task, Task.Delay(timeout, clock)).ConfigureAwait(false) == task;
    }

    private static string Describe(RunningProcess process, ProcessStop stop)
    {
        Task<ProcessOutcome> completion = process.Completion;
        string identity =
            $"pid {FormatPid(process.ProcessId)} started {FormatStart(process.StartTime)}";
        if (!completion.IsCompletedSuccessfully)
            return $"{identity} still running (stop {stop})";

        ProcessOutcome outcome = completion.Result with { Stop = stop, TaskPending = false };
        string state = outcome.Cancelled
            ? "stopped"
            : outcome.Error is not null
                ? $"failed: {outcome.Error.Message}"
                : $"exit {outcome.ExitCode}";
        return $"pid {FormatPid(outcome.ProcessId)} started {FormatStart(outcome.StartTime)} "
            + $"{state} (stop {outcome.Stop}, task {(outcome.TaskPending ? "pending" : "completed")})";
    }

    private static string FormatPid(int? processId) => processId?.ToString() ?? "unknown";

    private static string FormatStart(DateTime? startTime) =>
        startTime?.ToString("O") ?? "unknown";

    private async Task RecordAdBreakAsync(
        Func<Session, int, DateTimeOffset, int, CancellationToken, Task> append,
        Session session,
        int part,
        DateTimeOffset detectedAt,
        int announcedSeconds)
    {
        try
        {
            await Task.Run(
                    () => append(session, part, detectedAt, announcedSeconds, CancellationToken.None))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not store ad break ({Seconds}s) for session {SessionId} part {Part}; recording continues.",
                announcedSeconds,
                session.Id,
                part);
        }
    }
}
