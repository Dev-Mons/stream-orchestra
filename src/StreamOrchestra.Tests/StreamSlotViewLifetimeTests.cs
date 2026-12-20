using Microsoft.Web.WebView2.Wpf;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

public sealed class StreamSlotViewLifetimeTests
{
    [Fact]
    public async Task DetachedSlot_ToleratesLateOverlayAndSyncRequests()
    {
        var profileRoot = Directory.CreateTempSubdirectory();
        var completion = new TaskCompletionSource<SyncCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(async () =>
        {
            try
            {
                var profiles = new WebViewProfileService(profileRoot.FullName);
                var slot = new StreamSlotView(
                    new SlotConfiguration(2, profiles.GetGroupForSlot(2)), profiles, new StreamNavigationService());

                // A detached slot has no screen coordinates even if a popup refresh was already requested.
                slot.SetRemoveModeActive(true);
                slot.RefreshOverlayPlacement();
                slot.SetRemoveModeActive(false);
                slot.SetSwapModeActive(true);
                slot.SetSwapModeActive(false);

                ((WebView2)slot.FindName("Browser")).Dispose();
                slot.SetSyncAudioCapture(false);
                completion.SetResult(await slot.ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.ResetRate)));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        try
        {
            thread.Start();
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(SyncCommandStage.Failed, result.Stage);
            Assert.Equal("webview-unavailable", result.OutcomeCode);
        }
        finally
        {
            profileRoot.Delete(recursive: true);
        }
    }
}
