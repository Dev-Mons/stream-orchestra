using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

// UI thread only. Keep the intended location until the browser confirms navigation.
internal sealed class WorkspaceRestoreRun : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<int, WorkspaceSlot> pending = [];
    private readonly Dictionary<int, CancellationTokenSource> attempts = [];
    private readonly Dictionary<int, Exception?> results = [];
    // Missing = pending or skipped, null = opened, exception = failed.
    public IReadOnlyDictionary<int, Exception?> Results => results;
    public CancellationToken Token { get; }
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Finished => completion.Task.IsCompletedSuccessfully;
    public Task Completion => completion.Task;
    internal TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(45);

    private readonly int capacity;
    private readonly SemaphoreSlim limit;
    private readonly RestoreGroupLocks groups;

    public WorkspaceRestoreRun(int maxConcurrentRestores = 1, RestoreGroupLocks? groupLocks = null)
    {
        Token = lifetime.Token;
        capacity = Math.Clamp(maxConcurrentRestores, 1, 5);
        limit = new SemaphoreSlim(capacity, capacity);
        groups = groupLocks ?? new RestoreGroupLocks();
    }

    internal static int MaxConcurrentRestores =>
        int.TryParse(Environment.GetEnvironmentVariable("STREAM_ORCHESTRA_MAX_CONCURRENT_RESTORES"), out var n)
            ? Math.Clamp(n, 1, 5) : 1;

    public WorkspaceSlot? Pending(int id) => pending.GetValueOrDefault(id);

    public static WorkspaceSlot Capture(WorkspaceRestoreRun? run, int id, string url, string name,
        int volume, string group, bool muted = false, ChannelSettings? channel = null)
    {
        var target = run?.Pending(id);
        return new WorkspaceSlot
        {
            SlotId = id,
            StreamName = target?.StreamName ?? name,
            StreamUrl = target?.StreamUrl ?? url,
            VolumePercent = new VolumePolicy(volume).Setting,
            Muted = muted,
            Channel = channel ?? new(),
            ProfileGroupId = group
        };
    }

    public void Forget(int id)
    {
        pending.Remove(id);
        results.Remove(id);
        if (attempts.Remove(id, out var attempt))
            attempt.Cancel();
    }

    public void KeepUnopened(IEnumerable<WorkspaceSlot> slots)
    {
        Remember(slots);
        completion.TrySetResult();
    }

    private void Remember(IEnumerable<WorkspaceSlot> slots)
    {
        foreach (var slot in slots)
            pending[slot.SlotId] = slot;
    }

    public async Task RestoreAsync(IEnumerable<WorkspaceSlot> slots,
        Func<WorkspaceSlot, CancellationToken, Task> navigate, Action<int, Exception> failed)
    {
        Remember(slots);
        var ids = pending.Keys.Order().ToArray();
        if (capacity == 1)
        {
            foreach (var id in ids)
            {
                if (Token.IsCancellationRequested) return;
                await TryAsync(id, navigate, failed);
            }
        }
        else
        {
            await Task.WhenAll(ids.Select(id => TryAsync(id, navigate, failed)));
        }
        if (!Token.IsCancellationRequested) completion.TrySetResult();
    }

    public async Task TryAsync(int id, Func<WorkspaceSlot, CancellationToken, Task> navigate,
        Action<int, Exception> failed)
    {
        if (Token.IsCancellationRequested || !pending.TryGetValue(id, out var target) || attempts.ContainsKey(id))
            return;

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(Token);
        results.Remove(id);
        attempts.Add(id, attempt);
        try
        {
            // Acquire the profile first so queued siblings never consume global capacity.
            var groupId = SlotProfileGroupMapping.GetGroupIdForSlot(id);
            var group = groups.For(groupId);
            await group.WaitAsync(attempt.Token);
            try
            {
                await groups.WaitForReleaseAsync(groupId, attempt.Token);
                await limit.WaitAsync(attempt.Token);
                try
                {
                    attempt.Token.ThrowIfCancellationRequested();
                    await navigate(target, attempt.Token).WaitAsync(AttemptTimeout, attempt.Token);
                }
                finally { limit.Release(); }
            }
            finally { group.Release(); }
            if (!attempt.IsCancellationRequested)
            {
                pending.Remove(id);
                results[id] = null;
            }
        }
        catch (Exception error)
        {
            if (!attempt.IsCancellationRequested)
            {
                attempt.Cancel();
                results[id] = error;
                failed(id, error);
            }
        }
        finally
        {
            attempts.Remove(id);
        }
    }

    public void Dispose()
    {
        completion.TrySetCanceled(Token);
        lifetime.Cancel();
        lifetime.Dispose();
    }
}

internal sealed class RestoreGroupLocks
{
    private readonly Dictionary<string, SemaphoreSlim> gates = SlotProfileGroupMapping.GroupIds
        .ToDictionary(id => id, _ => new SemaphoreSlim(1, 1), StringComparer.OrdinalIgnoreCase);

    public SemaphoreSlim For(string id) => gates[id];

    // A preset switch cancels the waiter, but cannot accelerate SOOP session release.
    private readonly Dictionary<string, Task> releases = new(StringComparer.OrdinalIgnoreCase);

    public Task BeginReleaseAsync(string id, TimeSpan delay, CancellationToken token)
    {
        var release = releases[id] = Task.Delay(delay);
        return release.WaitAsync(token);
    }

    public Task WaitForReleaseAsync(string id, CancellationToken token) =>
        releases.TryGetValue(id, out var release) ? release.WaitAsync(token) : Task.CompletedTask;
}
