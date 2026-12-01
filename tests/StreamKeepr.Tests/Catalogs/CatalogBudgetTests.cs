using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Infrastructure.Catalogs;

namespace StreamKeepr.Tests.Catalogs;

public sealed class CatalogBudgetTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public void The_token_cancels_when_the_budget_expires_but_the_caller_stays_live()
    {
        using var caller = new CancellationTokenSource();
        using var budget = new CatalogBudget(_clock, Timeout, caller.Token);

        _clock.Advance(Timeout - TimeSpan.FromMilliseconds(1));
        Assert.False(budget.Token.IsCancellationRequested);

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(budget.Token.IsCancellationRequested);
        Assert.False(caller.IsCancellationRequested);
    }

    [Fact]
    public async Task The_token_cancels_when_the_caller_leaves_before_the_budget_expires()
    {
        using var caller = new CancellationTokenSource();
        using var budget = new CatalogBudget(_clock, Timeout, caller.Token);

        await caller.CancelAsync();

        Assert.True(budget.Token.IsCancellationRequested);
    }
}
