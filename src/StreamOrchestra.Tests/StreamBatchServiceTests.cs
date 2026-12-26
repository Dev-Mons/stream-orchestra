using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class StreamBatchServiceTests
{
    private readonly StreamBatchService service = new();

    private static SlotRuntimeState Slot(int id, bool occupied = false) =>
        new(id, $"channel {id}", occupied ? $"https://example.org/{id}" : "about:blank", false, "A");

    private static string Addresses(int count) =>
        string.Join("\r\n", Enumerable.Range(1, count).Select(n => $"https://example.com/{n}"));

    [Fact]
    public void MixedLinesIgnoreBlanksNormalizeHostAndKeepPathCase()
    {
        Assert.Empty(service.Parse("\r\n \t\n"));
        var rows = service.Parse("  example.com/Live \rHTTPS://EXAMPLE.COM:443/Live\n\nhttps://example.com/live\r\n" +
            "https://example.com/live?x=2\nlocalhost\nhttp://127.0.0.1:8080/test");
        Assert.Equal("https://example.com/Live", rows[0].Url);
        Assert.Equal([BatchStatus.Ready, BatchStatus.Duplicate, BatchStatus.Ready, BatchStatus.Ready,
            BatchStatus.Ready, BatchStatus.Ready], rows.Select(r => r.Status));
    }

    [Theory]
    [InlineData("about:blank")]
    [InlineData("bad")]
    [InlineData("http://")]
    [InlineData("https:/wrong.com")]
    [InlineData("file:///C:/file")]
    [InlineData("ftp://example.com")]
    [InlineData("https://a.com https://b.com")]
    [InlineData("https://user:password@site.org")]
    [InlineData("javascript:alert(1)")]
    public void InvalidAddressesAreNeverPlanned(string input)
    {
        var plan = service.Plan(service.Parse(input), null, [], []);
        Assert.Equal(BatchStatus.Invalid, Assert.Single(plan.Rows).Status);
        Assert.Empty(plan.Targets);
        Assert.Null(plan.Layout);
    }

    [Fact]
    public void LimitCountsOnlyUniqueValidLinesAndDoesNotExpandBeyondSixteen()
    {
        var rows = service.Parse("bad\nhttps://example.com/1\n" + Addresses(18) + "\nhttps://example.com/18");
        var plan = service.Plan(rows, null, [], []);
        Assert.Equal(16, plan.Layout!.Slots.Count);
        Assert.Equal(Enumerable.Range(1, 16), plan.Targets.Select(t => t.SlotId!.Value));
        Assert.Equal(2, rows.Count(r => r.Status == BatchStatus.Duplicate));
        Assert.Equal(2, rows.Count(r => r.Status == BatchStatus.Overflow));
        Assert.False(plan.RequiresConfirmation);
    }

    [Fact]
    public void FillsEmptyThenExpandsWithExactSavedOrTemporaryTemplatePreservingBrowserIds()
    {
        var layout = RuntimeLayout.Bind(RuntimeLayout.Grid(2), [8, 5]);
        SlotRuntimeState[] visible = [Slot(8, true), Slot(5)];
        var one = service.Plan(service.Parse(Addresses(1)), layout, visible, []);
        Assert.Same(layout, one.Layout);
        Assert.Equal(5, Assert.Single(one.Targets).SlotId);
        var saved = RuntimeLayout.Grid(3, "세 칸", "custom");
        var two = service.Plan(service.Parse(Addresses(2)), layout, visible, [saved]);
        Assert.Equal("세 칸", two.Layout!.Name);
        Assert.Equal([8, 5, 1], two.Layout.Slots.Select(s => s.SlotId));
        Assert.Equal([5, 1], two.Targets.Select(r => r.SlotId!.Value));
        var three = service.Plan(service.Parse(Addresses(3)), layout, visible, [saved]);
        Assert.Equal("임시 4화면", three.Layout!.Name);
        Assert.Equal([5, 1, 2], three.Targets.Select(r => r.SlotId!.Value));
        Assert.False(three.RequiresConfirmation);
    }

    [Fact]
    public async Task OnlyUnavoidableReplacementsRequireApprovalBeforeAnyMutation()
    {
        var visible = Enumerable.Range(1, 16).Select(i => Slot(i, i != 6)).ToArray();
        var layout = RuntimeLayout.Grid(16);
        var plan = service.Plan(service.Parse(Addresses(2)), layout, visible, []);
        Assert.Equal([6, 1], plan.Targets.Select(r => r.SlotId!.Value));
        Assert.Null(plan.Rows[0].Replacing);
        Assert.Equal(visible[0], plan.Rows[1].Replacing);
        Assert.Contains("https://example.org/1", plan.Rows[1].Description);
        Assert.Contains("https://example.com/2", plan.Rows[1].Description);
        var explicitTarget = service.Plan(service.Parse(Addresses(1)), layout, visible, [], 7);
        Assert.Equal(7, Assert.Single(explicitTarget.Targets).SlotId);
        Assert.True(explicitTarget.RequiresConfirmation);

        var calls = new List<int>();
        Task<IReadOnlyList<BatchFailure>> Execute(bool confirmed) =>
            StreamBatchService.ExecuteAsync(plan, confirmed,
                _ => { calls.Add(0); return Task.CompletedTask; },
                (slot, _) => { calls.Add(slot.SlotId); return Task.CompletedTask; }, new(), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(false));
        Assert.Empty(calls);
        Assert.Empty(await Execute(true));
        Assert.Equal([0, 6, 1], calls);
    }

    [Fact]
    public async Task StopInterruptsProfileReleaseWaitWithoutShorteningTheRelease()
    {
        var groups = new RestoreGroupLocks();
        using var stop = new CancellationTokenSource();
        var plan = service.Plan(service.Parse(Addresses(3)), null, [], []);
        var calls = new List<int>();
        Task? release = null;
        var execution = StreamBatchService.ExecuteAsync(plan, false, _ => Task.CompletedTask, (slot, _) =>
        {
            calls.Add(slot.SlotId);
            release = groups.BeginReleaseAsync("A", TimeSpan.FromSeconds(5), default);
            return Task.CompletedTask;
        }, groups, stop.Token);
        Assert.Equal([1], calls);
        Assert.False(execution.IsCompleted);
        Assert.Equal(0, groups.For("A").CurrentCount);
        stop.Cancel();
        var stopped = await execution.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal([2, 3], stopped.Select(f => f.SlotId));
        Assert.All(stopped, f => Assert.Equal("중지됨", f.Error));
        Assert.Equal([1], calls);
        Assert.Equal(1, groups.For("A").CurrentCount);
        Assert.False(release!.IsCompleted);
        Assert.False(groups.WaitForReleaseAsync("A", default).IsCompleted);
    }

    [Fact]
    public async Task StopPreservesCompletedSlotsAndDoesNotStartQueuedNavigations()
    {
        using var stop = new CancellationTokenSource();
        var plan = service.Plan(service.Parse(Addresses(3)), null, [], []);
        var calls = new List<int>();
        var failures = await StreamBatchService.ExecuteAsync(plan, false, _ => Task.CompletedTask, (slot, token) =>
        {
            calls.Add(slot.SlotId);
            if (slot.SlotId == 2) stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, new(), stop.Token);
        Assert.Equal([1, 2], calls);
        Assert.Equal([2, 3], failures.Select(f => f.SlotId));
        Assert.All(failures, f => Assert.Equal("중지됨", f.Error));
        var unattempted = failures[1] with { Replacing = Slot(3, true) };
        var retry = service.Retry([unattempted], ["example.com/revised"]);
        Assert.True(retry.RequiresConfirmation);
        Assert.Equal(3, Assert.Single(retry.Targets).SlotId);
    }

    [Fact]
    public async Task FailuresStayBoundToTheirOriginalSlotsAndSuccessIsNeverRepeated()
    {
        var plan = service.Plan(service.Parse(Addresses(4)), null, [], []);
        var calls = new List<int>();
        Task Navigate(WorkspaceSlot slot, CancellationToken token)
        {
            calls.Add(slot.SlotId);
            if (slot.StreamUrl.EndsWith("/2") || slot.StreamUrl.EndsWith("/4")) throw new TimeoutException();
            return Task.CompletedTask;
        }
        var failures = await StreamBatchService.ExecuteAsync(plan, false, _ => Task.CompletedTask, Navigate, new(), default);
        Assert.Equal([2, 4], failures.Select(f => f.SlotId));
        Assert.Equal(BatchStatus.Invalid, service.Retry(failures, ["", "example.org"]).Rows[0].Status);
        var retry = service.Retry(failures, ["example.org/a", "example.org/b"]);
        Assert.Empty(await StreamBatchService.ExecuteAsync(retry, false, _ => throw new Exception(), Navigate, new(), default));
        Assert.Equal([1, 2, 2, 3, 4, 4], calls.Order());
    }
}
