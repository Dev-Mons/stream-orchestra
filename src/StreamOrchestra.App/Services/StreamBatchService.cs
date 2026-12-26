using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal enum BatchStatus { Ready, Duplicate, Invalid, Overflow }

internal sealed record BatchRow(string Input, BatchStatus Status, string? Url = null,
    int? SlotId = null, SlotRuntimeState? Replacing = null)
{
    public string Description => Status switch
    {
        BatchStatus.Invalid => $"잘못된 주소  ·  {Input}",
        BatchStatus.Duplicate => $"중복  ·  {Input}",
        BatchStatus.Overflow => $"16칸 초과  ·  {Input}",
        _ when Replacing is { } old => $"{SlotId}번 교체  ·  {old.StreamName} ({old.StreamUrl})  →  {Url}",
        _ => $"{SlotId}번 열기  ·  {Url}"
    };
}

internal sealed record BatchPlan(LayoutPreset? Layout, IReadOnlyList<BatchRow> Rows)
{
    public IEnumerable<BatchRow> Targets => Rows.Where(r => r.SlotId.HasValue);
    public bool RequiresConfirmation => Rows.Any(r => r.Replacing != null);
}

internal sealed record BatchFailure(int SlotId, string Url, string Error, SlotRuntimeState? Replacing = null);

internal sealed class StreamBatchService
{
    private readonly StreamNavigationService navigation = new();
    private readonly LayoutTemplateCandidateService candidates = new();

    public IReadOnlyList<BatchRow> Parse(string input)
    {
        var rows = new List<BatchRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in input.AsSpan().EnumerateLines())
        {
            var value = line.Trim().ToString();
            if (value.Length == 0) continue;
            var url = Normalize(value);
            var status = url is null ? BatchStatus.Invalid :
                !seen.Add(url) ? BatchStatus.Duplicate :
                seen.Count > 16 ? BatchStatus.Overflow : BatchStatus.Ready;
            rows.Add(new BatchRow(value, status, url));
        }
        return rows;
    }

    private string? Normalize(string value)
    {
        // A pasted line must be a single address. Do not extract a URL from arbitrary prose.
        if (value.Any(char.IsWhiteSpace) || value.Contains('\\') ||
            !Uri.TryCreate(navigation.NormalizeUrl(value), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 ||
            uri.HostNameType == UriHostNameType.Basic ||
            (!value.Contains("://") && !uri.Host.Contains('.') && !uri.IsLoopback &&
                uri.HostNameType != UriHostNameType.IPv6))
            return null;
        return uri.AbsoluteUri;
    }

    public BatchPlan Plan(IReadOnlyList<BatchRow> rows, LayoutPreset? current,
        IReadOnlyList<SlotRuntimeState> visible, IReadOnlyList<LayoutPreset> saved, int? targetId = null)
    {
        var count = rows.Count(r => r.Status == BatchStatus.Ready);
        if (count == 0) return new(current, rows);
        var occupied = visible.Where(s => s.StreamUrl != "about:blank").ToDictionary(s => s.SlotId);
        var ids = visible.Select(s => s.SlotId).ToList();
        var layout = current;
        if (targetId.HasValue)
        {
            if (count != 1 || !ids.Contains(targetId.Value))
                throw new ArgumentException("한 주소를 열 화면을 선택하세요.", nameof(targetId));
            ids = [targetId.Value];
        }
        else
        {
            var needed = Math.Min(16, occupied.Count + count);
            if (needed > ids.Count)
            {
                var template = candidates.GetTemplatesForSlotCountOrTemporary(saved, needed).First();
                var extra = template.Slots.Select(s => s.SlotId).Concat(Enumerable.Range(1, 16))
                    .Except(ids).Take(needed - ids.Count).ToArray();
                ids.AddRange(extra);
                layout = RuntimeLayout.Bind(template, ids);
            }
        }

        // Stable order within both groups preserves the current template's slot order.
        var targets = new Queue<int>(ids.OrderBy(occupied.ContainsKey));
        return new(layout, rows.Select(row =>
        {
            if (row.Status != BatchStatus.Ready) return row;
            var id = targets.Dequeue();
            return row with { SlotId = id, Replacing = occupied.GetValueOrDefault(id) };
        }).ToArray());
    }

    public BatchPlan Retry(IReadOnlyList<BatchFailure> failures, IReadOnlyList<string> corrections)
    {
        if (failures.Count != corrections.Count) throw new ArgumentException(nameof(corrections));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return new(null, corrections.Select((value, index) =>
        {
            var url = Normalize(value.Trim());
            if (url is null) return new BatchRow(value, BatchStatus.Invalid);
            if (!seen.Add(url)) return new BatchRow(value, BatchStatus.Duplicate);
            return new BatchRow(value, BatchStatus.Ready, url, failures[index].SlotId, failures[index].Replacing);
        }).ToArray());
    }

    public static async Task<IReadOnlyList<BatchFailure>> ExecuteAsync(BatchPlan plan, bool confirmed,
        Func<LayoutPreset, Task> applyLayout, Func<WorkspaceSlot, CancellationToken, Task> navigate,
        RestoreGroupLocks groups, CancellationToken token)
    {
        if (plan.RequiresConfirmation && !confirmed)
            throw new InvalidOperationException("교체할 방송을 먼저 확인하세요.");
        token.ThrowIfCancellationRequested();
        var targets = plan.Targets.Select(r => new WorkspaceSlot { SlotId = r.SlotId!.Value, StreamUrl = r.Url! }).ToArray();
        if (targets.Length == 0) return [];
        if (plan.Layout != null) await applyLayout(plan.Layout);

        // Reuse per-profile serialization and navigation timeouts without retrying unrelated session failures.
        var run = new WorkspaceRestoreRun(WorkspaceRestoreRun.MaxConcurrentRestores, groups);
        try
        {
            // Cancelling the run also wakes attempts waiting for a profile, release or capacity.
            using var stop = token.Register(run.Dispose);
            run.KeepUnopened(targets);
            await Task.WhenAll(targets.Select(t => run.TryAsync(t.SlotId, navigate, (_, _) => { })));

            // Cancelled attempts have no result. A recorded null means the slot already opened.
            var failures = new List<BatchFailure>();
            foreach (var target in targets)
            {
                if (run.Results.TryGetValue(target.SlotId, out var error) && error == null) continue;
                failures.Add(new(target.SlotId, target.StreamUrl,
                    error is null or OperationCanceledException ? "중지됨" : error.Message));
            }
            return failures;
        }
        finally
        {
            // The registration has been removed, and Dispose cancels the run's lifetime token.
            if (!run.Token.IsCancellationRequested) run.Dispose();
        }
    }
}
