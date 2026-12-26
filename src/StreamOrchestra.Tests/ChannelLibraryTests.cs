using System.Text.Json;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

internal sealed class ChannelClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(int minutes = 1) => now = now.AddMinutes(minutes);
}

public sealed class ChannelLibraryTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
    private ChannelLibrary Load() => new(new FavoriteStorageService(dir.FullName));
    public void Dispose() => DesktopCleanup.Delete(dir);

    [Fact]
    public void LegacyFavoritesKeepFieldsAndOrderAcrossGroupQueueAndAlertChanges()
    {
        var storage = new FavoriteStorageService(dir.FullName);
        File.WriteAllText(storage.FavoritesFilePath, """
            [{"id":"old","name":"기존","url":"https://play.sooplive.co.kr/bj1/123",
              "memo":"메모","platform":"SOOP","lastUsedAt":"2025-01-01T00:00:00Z"}]
            """);
        var library = Load();
        var first = library.Favorites.Single();
        var second = library.SaveChannel(null, "둘", "bj2");
        var other = library.SaveChannel(null, "수동", "https://example.org/hello");
        Assert.Throws<ArgumentException>(() => library.SaveChannel(null, "중복", "www.sooplive.com/station/BJ1"));
        Assert.Throws<ArgumentException>(() => library.SaveChannel(null, "무효", "javascript:alert(1)"));
        Assert.Throws<ArgumentException>(() => library.SetAlerts([other], true));
        library.CreateGroup(" 합방 ");
        library.Add("합방", [first, second, first]);
        library.Add(ChannelLibrary.Waiting, [second, other]);
        library.Move("합방", second, -1);
        library.Move(ChannelLibrary.All, second, -1);
        library.SetAlerts([first], true);
        library.SaveChannel("old", "새 이름", first.Url);

        library = Load();
        Assert.Equal(["둘", "새 이름", "수동"], library.Favorites.Select(f => f.Name));
        Assert.Equal(["둘", "새 이름"], library.Members("합방").Select(f => f.Name));
        Assert.Equal(["둘", "수동"], library.Members(ChannelLibrary.Waiting).Select(f => f.Name));
        Assert.True(library.AlertsEnabled(library.Favorites[1]));
        using var json = JsonDocument.Parse(File.ReadAllText(storage.FavoritesFilePath));
        Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
        var old = storage.LoadFavorites().Single(f => f.Id == "old");
        Assert.Equal(first.LastUsedAt, old.LastUsedAt);
        Assert.Equal("메모", old.Memo);
        library.Remove(ChannelLibrary.All, [library.Favorites[0]]);
        library = Load();
        Assert.Equal("새 이름", library.Members("합방").Single().Name);
        Assert.Equal("수동", library.Members(ChannelLibrary.Waiting).Single().Name);
        library.DeleteGroup("합방");
        Assert.DoesNotContain("합방", Load().Names);
        Assert.Equal(2, Load().Favorites.Count);
    }

    [Theory]
    [InlineData("https://www.sooplive.com/station/Test/board", "test")]
    [InlineData("https://play.sooplive.co.kr/test/999?x=1", "test")]
    [InlineData("https://ch.sooplive.co.kr/Test", "test")]
    [InlineData("https://play.sooplive.com.invalid/test", null)]
    [InlineData("https://play.sooplive.com/test%2Fabc", null)]
    [InlineData("https://www.sooplive.com/live/all", null)]
    public void OnlyKnownPublicChannelAddressesHaveLookupIds(string url, string? id) =>
        Assert.Equal(id, SoopChannel.Id(url));

    [Fact]
    public async Task TopLevelMenuPagesStayManualWithoutAlertsOrLookups()
    {
        var library = Load();
        foreach (var page in new[] { "live", "VOD", "esports", "directory", "station", "search", "login" })
        {
            var entry = library.SaveChannel(null, page, $"https://www.sooplive.co.kr/{page}/?from=menu");
            Assert.Null(SoopChannel.Id(entry.Url));
            Assert.Throws<ArgumentException>(() => library.SetAlerts([entry], true));
        }
        var lookups = 0;
        var monitor = new ChannelMonitor(library, (_, _) =>
        {
            lookups++;
            return Task.FromResult<string?>(null);
        }, new ChannelClock());
        await monitor.RefreshAsync(true, default);
        Assert.Equal(0, lookups);
        Assert.Equal(7, Load().Favorites.Count);
    }

    [Fact]
    public void StationRequiresExplicitOfflineOrPlausibleBroadcastAndMatchingUser()
    {
        Assert.Null(SoopChannel.Parse("abc", """{"station":{"user_id":"abc"},"broad":null}"""));
        foreach (var number in new[] { "123", "\"123\"" })
            Assert.Equal("https://play.sooplive.com/abc/123", SoopChannel.Parse("abc",
                """{"station":{"user_id":"ABC"},"broad":{"broad_no":""" + number + "}}"));
        foreach (var data in new[] { "{}", """{"station":{"user_id":"other"},"broad":null}""",
            """{"station":{"user_id":"abc"}}""", """{"station":{"user_id":"abc"},"broad":{}}""" })
            Assert.Throws<InvalidDataException>(() => SoopChannel.Parse("abc", data));
    }

    [Fact]
    public async Task OnlyOptedInTransitionsNotifyAndFailureBackoffPreservesConfirmation()
    {
        var library = Load();
        var subscribed = library.SaveChannel(null, "구독", "one");
        library.SaveChannel(null, "알림 끔", "two");
        library.SetAlerts([subscribed], true);
        var clock = new ChannelClock();
        var live = true;
        var error = false;
        var requests = 0;
        var monitor = new ChannelMonitor(library, (id, _) =>
        {
            requests++;
            if (error) throw new HttpRequestException();
            return Task.FromResult(live ? SoopChannel.Play(id) + "/10" : null);
        }, clock);
        var alerts = new List<ChannelNotice>();
        monitor.Started += alerts.Add;
        await monitor.RefreshAsync(false, default);
        Assert.Equal(1, requests);
        Assert.Empty(alerts);
        live = false;
        clock.Advance();
        await monitor.RefreshAsync(true, default);
        Assert.Equal(ChannelStatus.Offline, monitor.Check("one").Status(monitor.Now));
        live = true;
        clock.Advance();
        await monitor.RefreshAsync(true, default);
        Assert.Equal(subscribed, Assert.Single(alerts).Channel);
        var confirmed = monitor.Check("one");
        error = true;
        clock.Advance();
        foreach (var minutes in new[] { 1, 2, 4, 8, 15, 15 })
        {
            await monitor.RefreshAsync(false, default);
            var state = monitor.Check("one");
            Assert.Equal(ChannelStatus.Delayed, state.Status(monitor.Now));
            Assert.Equal(confirmed.CheckedAt, state.CheckedAt);
            Assert.Equal(confirmed.LastLiveUrl, state.LastLiveUrl);
            Assert.Equal(monitor.Now.AddMinutes(minutes), state.Due);
            var before = requests;
            await monitor.RefreshAsync(false, default);
            Assert.Equal(before, requests);
            Assert.Empty(monitor.LiveBatch([subscribed], []).Urls);
            clock.Advance(minutes);
        }
        error = false;
        await monitor.RefreshAsync(false, default);
        Assert.Single(alerts);
        Assert.Equal(0, monitor.Check("one").Failures);
        Assert.Equal(ChannelStatus.Live, monitor.Check("one").Status(monitor.Now));
        live = false;
        clock.Advance();
        await monitor.RefreshAsync(false, default);
        live = true;
        clock.Advance();
        await monitor.RefreshAsync(false, default);
        Assert.Equal(2, alerts.Count);
        clock.Advance(2);
        Assert.Equal(ChannelStatus.Delayed, monitor.Check("one").Status(monitor.Now));
    }

    [Fact]
    public async Task ConcurrentTicksSharePendingRequestAndDisablingAlertDuringLookupPreventsNotice()
    {
        var library = Load();
        var entry = library.SaveChannel(null, "A", "abc");
        library.SetAlerts([entry], true);
        var clock = new ChannelClock();
        var pending = new TaskCompletionSource<string?>();
        var requests = 0;
        var monitor = new ChannelMonitor(library, (_, _) =>
            ++requests == 1 ? Task.FromResult<string?>(null) : pending.Task, clock);
        var alerts = new List<ChannelNotice>();
        monitor.Started += alerts.Add;
        await monitor.RefreshAsync(false, default);
        clock.Advance();
        var first = monitor.RefreshAsync(true, default);
        await monitor.RefreshAsync(false, default);
        Assert.Equal(2, requests);
        library.SetAlerts([entry], false);
        pending.SetResult(SoopChannel.Play("abc") + "/9");
        await first;
        Assert.Empty(alerts);
    }

    [Fact]
    public async Task LiveOnlyFiltersOpenAliasesAndOverflowThenUsesBatchReplacementApproval()
    {
        var library = Load();
        foreach (var n in Enumerable.Range(1, 20)) library.SaveChannel(null, $"참가자 {n}", $"id{n}");
        library.CreateGroup("대회");
        library.Add("대회", library.Favorites);
        var monitor = new ChannelMonitor(library, (id, _) => id switch
        {
            "id1" => Task.FromResult<string?>(null),
            "id2" => throw new TimeoutException(),
            _ => Task.FromResult<string?>(SoopChannel.Play(id) + "/123")
        }, new ChannelClock());
        await monitor.RefreshAsync(true, default);
        const string playing = "https://play.sooplive.co.kr/ID3/765";
        var batch = monitor.LiveBatch(library.Members("대회"), [playing]);
        Assert.Equal(1, batch.AlreadyOpen);
        Assert.Equal(2, batch.Overflow);
        Assert.Equal(15, batch.Urls.Length);
        Assert.Equal(16, monitor.LiveBatch(library.Members("대회"), []).Urls.Length);
        Assert.Equal("https://play.sooplive.com/id4/123", batch.Urls[0]);
        var service = new StreamBatchService();
        SlotRuntimeState[] visible = [new(1, "참가자 3", playing, false, "A"),
            new(2, "빈 칸", "about:blank", false, "A"), new(3, "기존", "https://example.com/", false, "A")];
        var plan = service.Plan(service.Parse(string.Join("\n", batch.Urls)), RuntimeLayout.Grid(3),
            batch.OrderSlots(visible), []);
        Assert.Equal(2, plan.Targets.First().SlotId);
        Assert.Equal(3, plan.Targets.Last().Replacing!.SlotId);
        Assert.DoesNotContain(plan.Targets, row => row.SlotId == 1);
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => StreamBatchService.ExecuteAsync(plan, false,
            _ => { calls++; return Task.CompletedTask; }, (_, _) => { calls++; return Task.CompletedTask; }, new(), default));
        Assert.Equal(0, calls);
    }
}
