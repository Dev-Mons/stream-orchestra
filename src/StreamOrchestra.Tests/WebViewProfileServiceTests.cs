using System.Text.Json;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class WebViewProfileServiceTests : IDisposable
{
    private readonly string _profileRoot;

    public WebViewProfileServiceTests()
    {
        _profileRoot = Path.Combine(Path.GetTempPath(), "StreamOrchestra.Tests", Guid.NewGuid().ToString("N"));
    }

    [Theory]
    [InlineData(1, "A")]
    [InlineData(3, "A")]
    [InlineData(4, "B")]
    [InlineData(6, "B")]
    [InlineData(7, "C")]
    [InlineData(9, "C")]
    [InlineData(10, "D")]
    [InlineData(12, "D")]
    [InlineData(13, "E")]
    [InlineData(16, "E")]
    public void GetGroupForSlot_MapsSlotsToExpectedProfileGroups(int slotId, string expectedGroupId)
    {
        var service = new WebViewProfileService(_profileRoot);

        var group = service.GetGroupForSlot(slotId);

        Assert.Equal(expectedGroupId, group.Id);
        Assert.EndsWith($"Group{expectedGroupId}", group.UserDataFolder);
        Assert.True(Directory.Exists(group.UserDataFolder));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public void GetGroupForSlot_RejectsUnsupportedSlots(int slotId)
    {
        var service = new WebViewProfileService(_profileRoot);

        Assert.Throws<ArgumentOutOfRangeException>(() => service.GetGroupForSlot(slotId));
    }

    [Fact]
    public void BrowserDataGroupOptions_ShowExactlyTheMappedSlotsAndKeepExplorerFirst()
    {
        var service = new WebViewProfileService(_profileRoot);
        var options = MainWindow.CreateBrowserDataGroupOptions(service);

        Assert.Same(service.ExplorerGroup, options[0].Group);
        Assert.Equal("탐색 패널", options[0].DisplayName);
        Assert.Equal(SlotProfileGroupMapping.GroupIds, options.Skip(1).Select(option => option.Group.Id));
        foreach (var option in options.Skip(1))
        {
            var id = option.Group.Id;
            var slots = Enumerable.Range(1, SlotProfileGroupMapping.MaxSlotCount)
                .Where(slot => SlotProfileGroupMapping.GetGroupIdForSlot(slot) == id).ToArray();
            Assert.Equal(Enumerable.Range(slots[0], slots[^1] - slots[0] + 1), slots);
            Assert.Equal($"그룹 {id} ({slots[0]}~{slots[^1]}번 화면)", option.DisplayName);
        }
    }

    [Fact]
    public void Groups_ExposeOnlySlotProfileGroupsWithDistinctPersistentFolders()
    {
        var service = new WebViewProfileService(_profileRoot);

        var groups = service.Groups.OrderBy(group => group.Id).ToArray();

        Assert.Equal(["A", "B", "C", "D", "E"], groups.Select(group => group.Id));
        Assert.DoesNotContain(groups, group => group.Id == service.ExplorerGroup.Id);
        Assert.Equal(
            groups.Length,
            groups
                .Select(group => Path.GetFullPath(group.UserDataFolder))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count());
        Assert.All(
            groups,
            group =>
            {
                Assert.StartsWith(
                    Path.GetFullPath(_profileRoot),
                    Path.GetFullPath(group.UserDataFolder),
                    StringComparison.OrdinalIgnoreCase);
                Assert.True(Directory.Exists(group.UserDataFolder));
            });
    }

    [Fact]
    public void ExplorerGroup_UsesPersistentProfileFolder()
    {
        var service = new WebViewProfileService(_profileRoot);

        Assert.Equal("Explorer", service.ExplorerGroup.Id);
        Assert.EndsWith("GroupExplorer", service.ExplorerGroup.UserDataFolder);
        Assert.True(Directory.Exists(service.ExplorerGroup.UserDataFolder));
    }

    [Fact]
    public void RestoredSession_UsesExistingProfileFoldersAndKeepsExplorerSeparate()
    {
        // 기존 설치의 폴더와 슬롯 배정을 기준으로 런타임 변경 후에도 같은 데이터를 여는지 확인한다.
        string[] expectedGroups = ["A", "A", "A", "B", "B", "B", "C", "C", "C", "D", "D", "D", "E", "E", "E", "E"];
        foreach (var id in expectedGroups.Distinct().Append("Explorer"))
        {
            var folder = Directory.CreateDirectory(Path.Combine(_profileRoot, $"Group{id}"));
            File.WriteAllText(Path.Combine(folder.FullName, "marker.txt"), id);
        }

        // v0.25.1의 저장 형식을 현재 앱의 직렬화 설정과 독립적으로 구성한다.
        var storage = new PresetStorageService(Path.Combine(_profileRoot, "Data"));
        var slots = Enumerable.Range(1, 16).Select(slotId => new
        {
            slotId,
            streamUrl = $"https://example.com/{slotId}",
            profileGroupId = "Explorer" // 잘못된 저장값이 실제 슬롯 배정을 덮어쓰면 안 된다.
        });
        var state = new { lastSession = new { layoutId = "layout_4x4", slots } };
        File.WriteAllText(Path.Combine(storage.DataFolder, "appstate.json"), JsonSerializer.Serialize(state));

        var session = Assert.IsType<WorkspacePreset>(storage.LoadAppState()?.LastSession);
        var restore = new WorkspaceRestoreService(
            new WorkspacePresetNormalizationService(new StreamNavigationService()),
            new WorkspaceSlotVisibilityService());
        var restored = restore.Prepare(session, new LayoutPresetService().LoadBuiltInLayouts()).Workspace;
        var profiles = new WebViewProfileService(_profileRoot);

        Assert.Equal(expectedGroups, restored.Slots.Select(slot => slot.ProfileGroupId));
        foreach (var slot in restored.Slots)
        {
            var group = profiles.GetGroupForSlot(slot.SlotId);
            Assert.Equal($"https://example.com/{slot.SlotId}", slot.StreamUrl);
            Assert.Equal(slot.ProfileGroupId, group.Id);
            Assert.Equal(group.Id, File.ReadAllText(Path.Combine(group.UserDataFolder, "marker.txt")));
        }

        Assert.Equal("Explorer", File.ReadAllText(Path.Combine(profiles.ExplorerGroup.UserDataFolder, "marker.txt")));
    }

    [Fact]
    public void CreateEnvironmentOptions_CapsDiskCacheSize()
    {
        var options = WebViewProfileService.CreateEnvironmentOptions();

        Assert.Equal(64L * 1024 * 1024, WebViewProfileService.DiskCacheSizeBytes);
        Assert.Equal("--disk-cache-size=67108864", options.AdditionalBrowserArguments);
    }

    public void Dispose()
    {
        if (Directory.Exists(_profileRoot))
        {
            Directory.Delete(_profileRoot, recursive: true);
        }
    }
}
