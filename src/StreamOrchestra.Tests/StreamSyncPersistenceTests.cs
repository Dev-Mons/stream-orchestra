using System.IO;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class StreamSyncPersistenceTests : IDisposable
{
    private readonly string _dataFolder = Path.Combine(
        Path.GetTempPath(),
        "StreamOrchestra.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void SaveAndLoadWorkspaces_RoundTripsNormalizedSyncPreset()
    {
        var service = new PresetStorageService(_dataFolder);
        service.SaveWorkspaces([
            new WorkspacePreset
            {
                Id = "sync",
                Name = "Sync",
                Sync = new SyncGroupPreset
                {
                    MinimumSafetyDelayMs = 4200,
                    AudioAlignmentEnabled = false,
                    ReferenceSlotId = 3,
                    Members =
                    [
                        new SyncMemberPreset
                        {
                            SlotId = 3,
                            ManualDelayMs = 800,
                            CalibratedStreamUrl = "https://play.sooplive.com/channel?token=secret"
                        }
                    ]
                }
            }
        ]);

        var loaded = Assert.Single(service.LoadWorkspaces());
        Assert.Equal(4200, loaded.Sync.MinimumSafetyDelayMs);
        Assert.False(loaded.Sync.AudioAlignmentEnabled);
        Assert.Equal(3, loaded.Sync.ReferenceSlotId);
        service.SaveAppState(new AppState { LastSession = loaded });
        var session = service.LoadAppState()!.LastSession!.Sync;
        Assert.False(session.AudioAlignmentEnabled);
        Assert.Equal(3, session.ReferenceSlotId);
        Assert.Equal(800, Assert.Single(session.Members).ManualDelayMs);
        var member = Assert.Single(loaded.Sync.Members);
        Assert.Equal(3, member.SlotId);
        Assert.Equal(800, member.ManualDelayMs);
        Assert.Equal("https://play.sooplive.com/channel", member.CalibratedStreamUrl);
    }

    [Fact]
    public void LegacySessionDefaultsToAudioEnabledAndRejectsMissingReference()
    {
        var service = new PresetStorageService(_dataFolder);
        Directory.CreateDirectory(_dataFolder);
        File.WriteAllText(service.AppStateFilePath, """
            {"lastSession":{"name":"Legacy","sync":{"referenceSlotId":7,"members":[{"slotId":2}]}}}
            """);
        var sync = service.LoadAppState()!.LastSession!.Sync;
        Assert.True(sync.AudioAlignmentEnabled);
        Assert.Null(sync.ReferenceSlotId);
        Assert.Equal(2, Assert.Single(sync.Members).SlotId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataFolder))
        {
            Directory.Delete(_dataFolder, recursive: true);
        }
    }
}
