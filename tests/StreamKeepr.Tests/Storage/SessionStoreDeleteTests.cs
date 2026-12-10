using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Records;

namespace StreamKeepr.Tests.Storage;

/// <summary>
/// The store's delete decision: which sessions it deletes, which reasons it reports, and what the
/// caller's precondition sees. The folder, library entry and resume position stay the caller's
/// business and are covered where that caller lives.
/// </summary>
public sealed class SessionStoreDeleteTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Delete_removes_the_record_and_keeps_the_lock_entry()
    {
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);
        SemaphoreSlim gateBefore = context.Store.LockFor(context.Scope);

        Assert.Equal(SessionDeleteOutcome.Deleted, await context.Store.DeleteAsync(context.Scope, precondition: null, Ct));

        Assert.Null(await context.Store.TryLoadAsync(context.Scope, Ct));
        // Removing the entry would let a caller that already holds the old gate run beside one that
        // takes a fresh gate for the same folder, so the entry stays for the process's life.
        Assert.Same(gateBefore, context.Store.LockFor(context.Scope));
    }

    [Fact]
    public async Task Delete_reports_a_record_that_is_already_gone()
    {
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);

        Assert.Equal(SessionDeleteOutcome.Deleted, await context.Store.DeleteAsync(context.Scope, precondition: null, Ct));
        Assert.Equal(SessionDeleteOutcome.NotFound, await context.Store.DeleteAsync(context.Scope, precondition: null, Ct));
    }

    [Fact]
    public async Task Delete_refuses_a_scope_whose_channel_disagrees_with_the_record()
    {
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);
        // The library said somebody-else, the record says otherwise: two addresses for one id.
        Assert.True(SessionScope.TryCreate(context.Root, "somebodyelse", context.Session.Id, out SessionScope? wrongChannel));

        Assert.Equal(
            SessionDeleteOutcome.ChannelMismatch,
            await context.Store.DeleteAsync(wrongChannel, precondition: null, Ct));

        Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, Ct));
    }

    [Fact]
    public async Task Delete_refuses_a_session_that_is_still_recording()
    {
        using var context = new SessionStoreTestContext();
        context.WritePart(1, PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);

        Assert.Equal(
            SessionDeleteOutcome.StillRecording,
            await context.Store.DeleteAsync(context.Scope, precondition: null, Ct));

        Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, Ct));
    }

    [Fact]
    public async Task Delete_declines_when_the_precondition_says_no()
    {
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);

        Assert.Equal(
            SessionDeleteOutcome.RefusedByPrecondition,
            await context.Store.DeleteAsync(context.Scope, _ => false, Ct));

        Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, Ct));

        Assert.Equal(
            SessionDeleteOutcome.Deleted,
            await context.Store.DeleteAsync(context.Scope, _ => true, Ct));
        Assert.Null(await context.Store.TryLoadAsync(context.Scope, Ct));
    }

    [Fact]
    public async Task The_precondition_sees_the_stored_record()
    {
        using var context = new SessionStoreTestContext();
        await SeedCompleteAsync(context);
        await context.Store.SetKeptAsync(context.Scope, kept: true, Ct);

        // The rule a retention sweep writes is about the stored record, not a projection of it,
        // so a kept session stays put however stale the library entry is.
        Assert.Equal(
            SessionDeleteOutcome.RefusedByPrecondition,
            await context.Store.DeleteAsync(context.Scope, record => !record.IsKept, Ct));
        Assert.NotNull(await context.Store.TryLoadAsync(context.Scope, Ct));
    }

    private static async Task SeedCompleteAsync(SessionStoreTestContext context)
    {
        context.WritePart(1, PlaylistTestData.Segment("p001_00001.m4s", "2026-11-10T16:35:00Z", 60));
        context.WriteSegment(1, 1, 10);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await context.Store.FinalizeAsync(context.Session, Ct);
    }
}
