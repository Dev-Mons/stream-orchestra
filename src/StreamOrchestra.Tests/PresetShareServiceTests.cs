using System.Text.Json;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class PresetShareServiceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private PresetStorageService Storage => new(directory.FullName);
    private LayoutPresetService Layouts => new(directory.FullName);
    public void Dispose() => DesktopCleanup.Delete(directory);

    internal const string Sample = """
        {"version":1,"slots":[{"slotId":1,"channelId":"alpha","left":0,"top":0,"width":1,"height":1}]}
        """;

    private static WorkspacePreset Local(LayoutPreset layout) => new()
    {
        Id = "private_workspace",
        Name = @"C:\Users\Private\Recordings",
        LayoutId = layout.Id,
        Slots = layout.Slots.Select(s => new WorkspaceSlot
        {
            SlotId = s.SlotId, StreamName = "private-title", ProfileGroupId = @"C:\Users\Private\Browser",
            StreamUrl = $"https://play.sooplive.co.kr/Channel_{s.SlotId}/777?token=private-token&login=private#private",
            VolumePercent = 23, Muted = true, Channel = new() { Pinned = true, QualityPin = "private-value" }
        }).ToArray(),
        Sync = new() { Members = [new() { SlotId = 1, CalibratedStreamUrl = "https://private.test/?key=private" }] }
    };

    [Fact]
    public void EveryShippedLayoutAndRealSerializedWorkspaceRoundTrips()
    {
        var shipped = Layouts.LoadBuiltInLayouts();
        Assert.Contains(shipped, l => l.Slots.Count == 16);
        Assert.Contains(shipped, l => l.Id == "layout_8_small_1_main");
        foreach (var layout in shipped)
        {
            var local = Local(layout);
            Storage.SaveWorkspaces([local]);
            var json = File.ReadAllText(Storage.WorkspacesFilePath);
            Assert.Contains("profileGroupId", json);
            var legacy = PresetShareService.Preview(json, shipped);
            Assert.True(legacy.CanApply);
            Assert.Contains(legacy.Warnings, m => m.Contains("이전 형식"));
            var export = PresetShareService.Export(layout, Storage.LoadWorkspaces().Single());
            Assert.True(export.Preview.CanApply);
            Assert.DoesNotContain("private", export.Code, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("777", export.Code);
            using var share = JsonDocument.Parse(export.Code);
            Assert.Equal(["version", "slots"], share.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(1, share.RootElement.GetProperty("version").GetInt32());
            foreach (var slot in share.RootElement.GetProperty("slots").EnumerateArray())
            {
                Assert.Equal(["slotId", "channelId", "left", "top", "width", "height"],
                    slot.EnumerateObject().Select(p => p.Name));
                Assert.Equal("channel_" + slot.GetProperty("slotId").GetInt32(), slot.GetProperty("channelId").GetString());
            }
            var imported = PresetShareService.Preview(export.Code, []);
            Assert.Equal(legacy.Slots, imported.Slots);
            var saved = PresetImportService.SaveConfirmed(new(imported, layout.Name, null), Storage, Layouts);
            var restored = Layouts.LoadCustomLayouts().Single(l => l.Id == saved.Workspace.LayoutId);
            Assert.Equal(layout.Slots.Select(s => LayoutSlotBoundsCalculator.GetBounds(layout, s)),
                restored.Slots.Select(s => LayoutSlotBoundsCalculator.GetBounds(restored, s)));
            Assert.Equal(export.Code, PresetShareService.Export(restored, saved.Workspace).Code);
            Assert.Empty(saved.Workspace.Sync.Members);
            Assert.All(saved.Workspace.Slots, s =>
            {
                Assert.Equal(SlotProfileGroupMapping.GetGroupIdForSlot(s.SlotId), s.ProfileGroupId);
                Assert.Equal(100, s.VolumePercent);
                Assert.False(s.Muted);
                Assert.False(s.Channel.Pinned);
            });
        }
    }

    [Fact]
    public void ExplicitCustomGeometrySparseSlotIdsAndEmptySlotsSurviveWithoutHiddenChannels()
    {
        var layout = new LayoutPreset
        {
            Id = "private-id", Name = "private-name", GridColumns = 1, GridRows = 1,
            Slots = [new() { SlotId = 16, Width = .62345, Height = 1 },
                new() { SlotId = 7, Left = .62345, Top = .04, Width = .37655, Height = .96 }]
        };
        var workspace = new WorkspacePreset
        {
            Slots = [new() { SlotId = 16, StreamUrl = "https://www.sooplive.com/station/Player1?token=private" },
                new() { SlotId = 1, StreamUrl = "https://play.sooplive.com/hidden" }]
        };
        var (code, preview) = PresetShareService.Export(layout, workspace);
        Assert.DoesNotContain("private", code);
        Assert.DoesNotContain("hidden", code);
        Assert.Equal("player1", preview.Slots[0].ChannelId);
        Assert.Null(preview.Slots[1].ChannelId);
        Assert.Contains(preview.Warnings, w => w.Contains("빈 칸"));
        var path = Path.Combine(directory.FullName, "shared.json");
        File.WriteAllText(path, code);
        var read = PresetShareService.Preview(PresetShareService.ReadFile(path), []);
        var saved = PresetImportService.SaveConfirmed(new(read, "맞춤", null), Storage, Layouts);
        Assert.Equal(code, PresetShareService.Export(saved.Layout, saved.Workspace).Code);
        Assert.Equal("E", saved.Workspace.Slots.Single(s => s.SlotId == 16).ProfileGroupId);
        Assert.Equal("https://play.sooplive.com/player1", saved.Workspace.Slots.Single(s => s.SlotId == 16).StreamUrl);
        Assert.Equal("about:blank", saved.Workspace.Slots.Single(s => s.SlotId == 7).StreamUrl);
    }

    [Theory]
    [InlineData("https://www.sooplive.co.kr/Bj_123/?token=secret#ignored", "bj_123")]
    [InlineData("https://www.sooplive.com/Creator99", "creator99")]
    [InlineData("https://www.sooplive.com/station/Viewer/board?token=secret", "viewer")]
    [InlineData("https://play.sooplive.com/live/123", "live")]
    [InlineData("https://www.sooplive.co.kr/live", null)]
    [InlineData("https://sooplive.com/VOD/", null)]
    [InlineData("https://www.sooplive.com/esports?token=secret", null)]
    public void ChannelLibraryAndShareAgreeOnPublicIds(string address, string? expected)
    {
        var library = new ChannelLibrary(new FavoriteStorageService(directory.FullName));
        var entry = library.SaveChannel(null, "local name", address);
        Assert.Equal(expected, SoopChannel.Id(entry.Url));
        var (code, preview) = PresetShareService.Export(RuntimeLayout.Grid(1),
            new WorkspacePreset { Slots = [new WorkspaceSlot { SlotId = 1, StreamUrl = entry.Url }] });
        Assert.Equal(expected, Assert.Single(preview.Slots).ChannelId);
        Assert.Equal(expected, Assert.Single(PresetShareService.Preview(code, []).Slots).ChannelId);
        Assert.DoesNotContain("secret", code);
    }

    [Theory]
    [InlineData("file:///C:/private")]
    [InlineData(@"C:\Users\private")]
    [InlineData("https://play.sooplive.com.invalid/private")]
    [InlineData("https://play.sooplive.com@private.net/private")]
    [InlineData("https://user:private@play.sooplive.com/abc")]
    [InlineData("https://play.sooplive.com/user/private")]
    [InlineData("https://play.sooplive.com/path/../private")]
    [InlineData("https://play.sooplive.com/%70rivate")]
    [InlineData("https://www.sooplive.com/private")]
    [InlineData("https://play.sooplive.com/channel%2Fprivate?token=private")]
    public void UnrecognizedLocationsCannotEnterTheShareCode(string url)
    {
        var export = PresetShareService.Export(RuntimeLayout.Grid(1), new WorkspacePreset
        {
            Slots = [new() { SlotId = 1, StreamUrl = url, StreamName = "private" }]
        });
        Assert.Null(Assert.Single(export.Preview.Slots).ChannelId);
        Assert.DoesNotContain("private", export.Code);
        Assert.Contains(export.Preview.Warnings, w => w.Contains("지원하지 않는 주소"));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"version":2,"slots":[]}""")]
    [InlineData("""{"version":1,"version":1,"slots":[]}""")]
    [InlineData("""{"version":1,"slots":[null]}""")]
    [InlineData("""{"version":0,"layoutId":"unknown","slots":[]}""")]
    [InlineData("""{"version":1,"slots":[{}]}""")]
    public void BadCodeOrFileDoesNotReachStorage(string json)
    {
        var path = Path.Combine(directory.FullName, "bad.json");
        File.WriteAllText(path, json);
        var data = PresetShareService.Preview(PresetShareService.ReadFile(path), []);
        Assert.False(data.CanApply);
        Assert.NotEmpty(data.Errors);
        Assert.Throws<InvalidOperationException>(() =>
            PresetImportService.SaveConfirmed(new(data, "bad", null), Storage, Layouts));
        Assert.False(File.Exists(Storage.WorkspacesFilePath));
        Assert.False(File.Exists(Layouts.CustomLayoutFilePath));
    }

    [Theory]
    [InlineData("\"channelId\":\"alpha\",", "", "누락")]
    [InlineData("alpha", "https://example.org/", "지원하지")]
    [InlineData("alpha", "abc?token=private", "지원하지")]
    [InlineData("\"width\":1", "\"width\":1e999", "위치")]
    [InlineData("\"width\":1", "\"width\":0", "위치")]
    [InlineData("\"left\":0", "\"left\":-0.1", "위치")]
    [InlineData("\"slotId\":1", "\"slotId\":17", "범위")]
    [InlineData("\"slotId\":1", "\"slotId\":1,\"profileGroupId\":\"private\"", "지원하지")]
    [InlineData("\"version\":1", "\"version\":1,\"recordingPath\":\"private\"", "지원하지")]
    public void UnsafeOrMissingFieldsBlockApply(string match, string replacement, string diagnostic)
    {
        var preview = PresetShareService.Preview(Sample.Replace(match, replacement), []);
        Assert.False(preview.CanApply);
        Assert.Contains(preview.Errors, e => e.Contains(diagnostic));
        Assert.DoesNotContain("private", string.Join("", preview.Errors));
    }

    [Fact]
    public void DuplicateChannelsWarnButDuplicatePositionsOrOverflowBlockImport()
    {
        using var document = JsonDocument.Parse(Sample);
        var row = document.RootElement.GetProperty("slots")[0].GetRawText();
        var code = """{"version":1,"slots":[""" + string.Join(",", Enumerable.Repeat(row, 17)) + "]}";
        var data = PresetShareService.Preview(code, []);
        Assert.False(data.CanApply);
        Assert.Contains(data.Errors, e => e.Contains("중복 슬롯"));
        Assert.Contains(data.Errors, e => e.Contains("겹칩니다"));
        Assert.Contains(data.Errors, e => e.Contains("16칸 초과"));
        var layout = RuntimeLayout.Grid(2);
        var duplicate = PresetShareService.Export(layout, Local(layout)).Code.Replace("channel_2", "CHANNEL_1");
        data = PresetShareService.Preview(duplicate, []);
        Assert.True(data.CanApply);
        Assert.Contains(data.Warnings, e => e.Contains("중복 채널"));
    }

    [Fact]
    public void OversizedOrInvalidUtf8FilesAreRejected()
    {
        var path = Path.Combine(directory.FullName, "bad.json");
        File.WriteAllBytes(path, [0xff, 0x80]);
        Assert.Throws<System.Text.DecoderFallbackException>(() => PresetShareService.ReadFile(path));
        var tooLarge = Sample + new string(' ', 65536);
        File.WriteAllText(path, tooLarge);
        Assert.Throws<InvalidDataException>(() => PresetShareService.ReadFile(path));
        Assert.False(PresetShareService.Preview(tooLarge, []).CanApply);
    }

    [Fact]
    public void VersionZeroUsesOnlyKnownLayoutAndVisibleChannelPaths()
    {
        const string old = """
            {"version":0,"layoutId":"layout_2","name":"secret","slots":[
              {"slotId":1,"streamUrl":"https://ch.sooplive.co.kr/Alice?token=secret","profileGroupId":"Z"},
              {"slotId":7,"streamUrl":"https://play.sooplive.com/hidden/123"}]}
            """;
        Assert.False(PresetShareService.Preview(old, []).CanApply);
        var preview = PresetShareService.Preview(old, Layouts.LoadBuiltInLayouts());
        Assert.True(preview.CanApply);
        Assert.Contains(preview.Warnings, w => w.Contains("누락"));
        var saved = PresetImportService.SaveConfirmed(new(preview, "로컬", null), Storage, Layouts);
        Assert.Equal("https://play.sooplive.com/alice", saved.Workspace.Slots[0].StreamUrl);
        Assert.Equal("A", saved.Workspace.Slots[0].ProfileGroupId);
        Assert.All(saved.Workspace.Slots.Skip(1), slot => Assert.Equal("about:blank", slot.StreamUrl));
        Assert.DoesNotContain("secret", File.ReadAllText(Storage.WorkspacesFilePath));
    }

    [Fact]
    public void AmbiguousExistingNamesRequireNewNameWithoutOverwritingEitherRecord()
    {
        Storage.SaveWorkspaces([new WorkspacePreset { Id = "one", Name = "Match" },
            new WorkspacePreset { Id = "two", Name = "MATCH" }]);
        var bytes = File.ReadAllBytes(Storage.WorkspacesFilePath);
        var request = new PresetImport(PresetShareService.Preview(Sample, []), "match", "one");
        Assert.Throws<InvalidOperationException>(() => PresetImportService.SaveConfirmed(request, Storage, Layouts));
        Assert.Equal(bytes, File.ReadAllBytes(Storage.WorkspacesFilePath));
        Assert.Empty(Layouts.LoadCustomLayouts());
    }

    [Fact]
    public void NewNameAndExplicitOverwritePreserveOtherPresetsAndReuseMatchingGeometry()
    {
        var first = PresetShareService.Preview(Sample, []);
        var old = PresetImportService.SaveConfirmed(new(first, "Team", null), Storage, Layouts);
        var second = PresetShareService.Preview(Sample.Replace("alpha", "beta"), []);
        var original = File.ReadAllText(Storage.WorkspacesFilePath);
        foreach (var id in new[] { null, "wrong_id" })
            Assert.Throws<InvalidOperationException>(() =>
                PresetImportService.SaveConfirmed(new(second, " TEAM ", id), Storage, Layouts));
        Assert.Equal(original, File.ReadAllText(Storage.WorkspacesFilePath));
        var nextName = PresetImportService.NewName(Storage.LoadWorkspaces(), "Team");
        Assert.Equal("Team (2)", nextName);
        var copy = PresetImportService.SaveConfirmed(new(first, nextName, null), Storage, Layouts);
        var updated = PresetImportService.SaveConfirmed(new(second, "Team", old.Workspace.Id), Storage, Layouts);
        Assert.Equal(old.Workspace.Id, updated.Workspace.Id);
        Assert.Single(Layouts.LoadCustomLayouts());
        var presets = Storage.LoadWorkspaces();
        Assert.Equal(2, presets.Count);
        Assert.Equal("alpha", presets.Single(p => p.Id == copy.Workspace.Id).Slots[0].StreamName);
        Assert.Equal("beta", presets.Single(p => p.Id == old.Workspace.Id).Slots[0].StreamName);
    }
}
