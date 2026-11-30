using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Retention;

/// <summary>An <see cref="IRetentionSettingsView"/> with a scripted confirmation count; records saves.</summary>
internal sealed class FakeRetentionSettingsView : IRetentionSettingsView
{
    public event Action? Changed;

    public int? Days { get; set; }

    /// <summary>What <see cref="ExpiredIfSetTo"/> reports for any proposed value.</summary>
    public int Expired { get; set; }

    /// <summary>Every period passed to <see cref="SetDaysAsync"/>, in order.</summary>
    public List<int?> Saved { get; } = [];

    public int ExpiredIfSetTo(int? days) => days is null ? 0 : Expired;

    public Task SetDaysAsync(int? days, CancellationToken ct)
    {
        Saved.Add(days);
        Days = days;
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
    }
}
