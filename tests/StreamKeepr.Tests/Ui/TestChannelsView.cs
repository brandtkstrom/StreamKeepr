using StreamKeepr.Infrastructure.Runtime;
using StreamKeepr.Ui;

namespace StreamKeepr.Tests.Ui;

internal sealed class TestChannelsView : IChannelsView
{
    public IReadOnlyList<ChannelView> Items { get; set; } = [];

    public int AllReads { get; private set; }

    public List<string> Calls { get; } = [];

    public Func<string, Task> OnAdd { get; set; } = _ => Task.CompletedTask;

    public Func<string, Task> OnRemove { get; set; } = _ => Task.CompletedTask;

    public Func<string, Task> OnStop { get; set; } = _ => Task.CompletedTask;

    public Func<string, Task> OnResume { get; set; } = _ => Task.CompletedTask;

    public event Action? Changed { add { } remove { } }

    public IReadOnlyList<ChannelView> All
    {
        get
        {
            AllReads++;
            return Items;
        }
    }

    public Task AddAsync(string login, CancellationToken ct)
    {
        Calls.Add($"add:{login}");
        return OnAdd(login);
    }

    public Task RemoveAsync(string login, CancellationToken ct)
    {
        Calls.Add($"remove:{login}");
        return OnRemove(login);
    }

    public Func<string, ChannelRecordingStats?> OnStats { get; set; } = _ => null;

    public Func<string, bool, Task<ChannelRemovalResult>> OnRemoveAndDelete { get; set; } =
        (_, _) => Task.FromResult(new ChannelRemovalResult(0, 0));

    public ChannelRecordingStats? GetRecordingStats(string login) => OnStats(login);

    public Task<ChannelRemovalResult> RemoveAsync(string login, bool deleteRecordings, CancellationToken ct)
    {
        Calls.Add($"remove:{login}:delete={deleteRecordings}");
        return OnRemoveAndDelete(login, deleteRecordings);
    }

    public Func<string, bool, Task> OnSetKept { get; set; } = (_, _) => Task.CompletedTask;

    public Func<string, int> OnCountExpiredIfUnkept { get; set; } = _ => 0;

    public Task SetKeptAsync(string login, bool kept, CancellationToken ct)
    {
        Calls.Add($"kept:{login}:{kept}");
        return OnSetKept(login, kept);
    }

    public int CountExpiredIfUnkept(string login) => OnCountExpiredIfUnkept(login);

    public Task StopAsync(string login, CancellationToken ct)
    {
        Calls.Add($"stop:{login}");
        return OnStop(login);
    }

    public Task ResumeAsync(string login, CancellationToken ct)
    {
        Calls.Add($"resume:{login}");
        return OnResume(login);
    }

    public void Dispose()
    {
    }
}
