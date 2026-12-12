using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class RecordingLibraryTests
{
    private static readonly DateTimeOffset StartedAt =
        new(2026, 11, 10, 16, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Upsert_keeps_all_newest_first_and_find_returns_the_entry()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        var older = Summary("older", StartedAt);
        var newer = Summary("newer", StartedAt.AddMinutes(5));

        library.Upsert(older);
        library.Upsert(newer);

        Assert.Equal([newer, older], library.All);
        Assert.Same(newer, library.Find("newer"));
        Assert.Same(older, library.Find("older"));
        Assert.Null(library.Find("missing"));
    }

    [Fact]
    public void Upsert_replaces_an_existing_entry_and_keeps_a_deterministic_order()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        var first = Summary("b", StartedAt);
        var second = Summary("a", StartedAt);

        library.Upsert(first);
        library.Upsert(second);

        Assert.Equal(["a", "b"], library.All.Select(summary => summary.Id));
    }

    [Fact]
    public void Upsert_remove_and_mark_loaded_raise_changed()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        int changed = 0;
        library.Changed += () => changed++;

        Assert.False(library.IsLoaded);

        library.Upsert(Summary("one", StartedAt));
        Assert.Equal(1, changed);

        library.Upsert(Summary("one", StartedAt));
        Assert.Equal(2, changed);

        library.Remove("missing");
        Assert.Equal(2, changed);

        library.Remove("one");
        Assert.Equal(3, changed);
        Assert.Empty(library.All);

        library.MarkLoaded();
        Assert.True(library.IsLoaded);
        Assert.Equal(4, changed);

        library.MarkLoaded();
        Assert.Equal(4, changed);
    }

    [Fact]
    public void Concurrent_upserts_notify_subscribers_and_keep_every_entry()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        int changed = 0;
        library.Changed += () => Interlocked.Increment(ref changed);
        var summaries = Enumerable.Range(0, 50)
            .Select(index => Summary($"r{index}", StartedAt.AddSeconds(index)))
            .ToArray();

        Parallel.ForEach(summaries, library.Upsert);

        Assert.Equal(summaries.Length, Volatile.Read(ref changed));
        Assert.Equal(summaries.Length, library.All.Count);
    }

    [Fact]
    public void All_is_a_snapshot_that_later_upserts_do_not_mutate()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        library.Upsert(Summary("one", StartedAt));

        IReadOnlyList<RecordingSummary> snapshot = library.All;

        library.Upsert(Summary("two", StartedAt.AddMinutes(1)));

        Assert.Single(snapshot);
        Assert.Equal(2, library.All.Count);
    }

    [Fact]
    public void FindByStreamId_returns_the_recording_of_that_broadcast()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        RecordingSummary summary = Summary(
            "20261110T163000Z_431290118", StartedAt, streamId: "431290118");

        library.Upsert(summary);

        Assert.Same(summary, library.FindByStreamId("431290118"));
        Assert.Null(library.FindByStreamId("999"));
        // The recording id is not a watch-URL segment: the two lookups stay separate on purpose.
        Assert.Null(library.FindByStreamId("20261110T163000Z_431290118"));
    }

    [Fact]
    public void FindByStreamId_ignores_a_summary_that_never_learned_its_stream_id()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);

        library.Upsert(Summary("no-stream", StartedAt));

        Assert.Equal(["no-stream"], library.All.Select(summary => summary.Id));
        Assert.Null(library.FindByStreamId("no-stream"));
        Assert.Throws<ArgumentException>(() => library.FindByStreamId(" "));
    }

    [Fact]
    public void FindByStreamId_keeps_the_earlier_recording_when_two_claim_one_stream()
    {
        var library = new RecordingLibrary(new FakeTimeProvider(), NullLogger<RecordingLibrary>.Instance);
        RecordingSummary newer = Summary("newer", StartedAt.AddMinutes(5), streamId: "7");
        RecordingSummary older = Summary("older", StartedAt, streamId: "7");

        // Inserted newest first, so the winner cannot be an artifact of insertion order.
        library.Upsert(newer);
        library.Upsert(older);

        Assert.Same(older, library.FindByStreamId("7"));

        // Removing the winner promotes the survivor rather than leaving the stream unresolvable:
        // one rebuild keeps every derived lookup in step.
        library.Remove(older.Id);
        Assert.Same(newer, library.FindByStreamId("7"));
    }

    private static RecordingSummary Summary(
        string id, DateTimeOffset startedAt, string streamId = "") =>
        new(
            id,
            "streamer",
            $"Title {id}",
            "Just Chatting",
            startedAt,
            EndedAt: null,
            IsRecording: true,
            DurationSeconds: null,
            SizeBytes: 0,
            PartCount: 0,
            SegmentCount: 0,
            HasThumbnail: false,
            Chapters: [],
            StreamId: streamId);
}
