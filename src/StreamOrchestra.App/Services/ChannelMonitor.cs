using System.IO;
using System.Net.Http;
using System.Text.Json;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal enum ChannelStatus { Delayed, Offline, Live }

internal sealed record ChannelCheck(string? LastLiveUrl = null, DateTimeOffset? CheckedAt = null,
    int Failures = 0, DateTimeOffset Due = default)
{
    public ChannelStatus Status(DateTimeOffset now) =>
        CheckedAt == null || Failures != 0 || now - CheckedAt >= TimeSpan.FromMinutes(2)
            ? ChannelStatus.Delayed : LastLiveUrl == null ? ChannelStatus.Offline : ChannelStatus.Live;

    public string Describe(DateTimeOffset now)
    {
        if (CheckedAt is not { } time) return Failures == 0 ? "확인 대기" : "확인 지연 · 기록 없음";
        var last = LastLiveUrl == null ? "오프라인" : "방송 중";
        return (Status(now) == ChannelStatus.Delayed ? "확인 지연 · 이전 " : "") +
            $"{last} · {time.ToLocalTime():MM/dd HH:mm}";
    }
}

internal sealed record ChannelNotice(StreamEntry Channel, string Url);
internal sealed record ChannelBatch(string[] Urls, IReadOnlySet<string> Retained, int Overflow)
{
    public int AlreadyOpen => Retained.Count;

    // The batch planner replaces occupied slots in input order. Keep participants already
    // playing at the end of that order when unrelated streams need to be replaced.
    public SlotRuntimeState[] OrderSlots(SlotRuntimeState[] visible) =>
        AlreadyOpen > 0 && visible.Count(s => s.StreamUrl != "about:blank") + Urls.Length > 16
            ? visible.OrderBy(s => SoopChannel.Id(s.StreamUrl) is { } id && Retained.Contains(id)).ToArray()
            : visible;
}

// Called on the UI dispatcher. In-flight requests never hold a lock on the editable library.
internal sealed class ChannelMonitor(ChannelLibrary library,
    Func<string, CancellationToken, Task<string?>> lookup, TimeProvider clock)
{
    private readonly Dictionary<string, ChannelCheck> checks = [];
    private readonly HashSet<string> pending = [];
    private readonly SemaphoreSlim capacity = new(3);
    public event Action<ChannelNotice>? Started;
    public event Action? Changed;
    public DateTimeOffset Now => clock.GetUtcNow();
    public ChannelCheck Check(string id) => checks.GetValueOrDefault(id) ?? new();

    public Task RefreshAsync(bool includeAll, CancellationToken token)
    {
        var ids = library.Favorites.Where(f => includeAll || library.AlertsEnabled(f))
            .Select(f => SoopChannel.Id(f.Url)).OfType<string>().Distinct().ToArray();
        return Task.WhenAll(ids.Select(id => ObserveAsync(id, token)));
    }

    private async Task ObserveAsync(string id, CancellationToken token)
    {
        var previous = Check(id);
        if (previous.Due > Now || !pending.Add(id)) return;
        try
        {
            await capacity.WaitAsync(token);
            string? url;
            try
            {
                url = await lookup(id, token);
                token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or InvalidDataException or JsonException or
                    OperationCanceledException or TimeoutException)
            {
                var failures = Math.Min(5, previous.Failures + 1);
                checks[id] = previous with
                {
                    Failures = failures, Due = Now.AddMinutes(Math.Min(15, 1 << (failures - 1)))
                };
                Changed?.Invoke();
                return;
            }
            finally { capacity.Release(); }

            checks[id] = new ChannelCheck(url, Now, 0, Now.AddMinutes(1));
            Changed?.Invoke();
            // A failed lookup does not erase the last confirmed observation or re-arm an alert.
            if (previous.CheckedAt != null && previous.LastLiveUrl == null && url != null &&
                library.Favorites.FirstOrDefault(f => library.AlertsEnabled(f) && SoopChannel.Id(f.Url) == id)
                    is { } favorite)
                Started?.Invoke(new ChannelNotice(favorite, url));
        }
        finally { pending.Remove(id); }
    }

    public ChannelBatch LiveBatch(IEnumerable<StreamEntry> members, IEnumerable<string> openUrls)
    {
        var open = openUrls.Select(SoopChannel.Id).OfType<string>().ToHashSet();
        var urls = new List<string>();
        var retained = new HashSet<string>();
        var now = Now;
        foreach (var id in members.Select(f => SoopChannel.Id(f.Url)).OfType<string>().Distinct())
        {
            var check = Check(id);
            if (check.Status(now) != ChannelStatus.Live) continue;
            if (open.Contains(id)) retained.Add(id);
            else urls.Add(check.LastLiveUrl!);
        }
        var available = Math.Max(0, 16 - retained.Count);
        return new(urls.Take(available).ToArray(), retained, Math.Max(0, urls.Count - available));
    }
}
