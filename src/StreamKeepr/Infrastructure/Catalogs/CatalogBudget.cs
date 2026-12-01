namespace StreamKeepr.Infrastructure.Catalogs;

/// <summary>
/// A work budget of <c>timeout</c> linked to the caller's token. The token cancels when either
/// the budget expires or the caller leaves; callers tell the two apart by checking their own
/// token. A catalog creates one budget for a whole fan-out or one per dependency, which is the
/// per-catalog policy difference.
/// </summary>
internal sealed class CatalogBudget : IDisposable
{
    private readonly CancellationTokenSource _budget = new();
    private readonly CancellationTokenSource _linked;
    private readonly ITimer _timer;

    public CatalogBudget(TimeProvider clock, TimeSpan timeout, CancellationToken caller)
    {
        _timer = clock.CreateTimer(
            static state => ((CancellationTokenSource)state!).Cancel(),
            _budget,
            timeout,
            Timeout.InfiniteTimeSpan);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _budget.Token);
    }

    public CancellationToken Token => _linked.Token;

    public void Dispose()
    {
        _timer.Dispose();
        _linked.Dispose();
        _budget.Dispose();
    }
}
