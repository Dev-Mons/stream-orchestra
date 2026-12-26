using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

// One controller per visited slot/document. SOOP's popup uses window.opener to
// communicate with the live player, so navigating a standalone WebView won't work.
internal sealed class ChatSession(StreamSlotView slot, SoopChat source) : IDisposable
{
    private readonly TaskCompletionSource<bool> _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _popupUrl;
    private bool _disposed;

    public WebView2 Browser { get; } = new()
    {
        Visibility = Visibility.Collapsed,
        DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 20, 20, 22)
    };
    public bool Ready { get; private set; }
    public event Action? Failed;

    private const string RequestPopup = """
        (() => {
          const link = document.getElementById('popout_chat');
          if (!window.liveView || !link || link.closest('li')?.style.display === 'none') return false;
          const info = window.liveView.LiveViewInfo;
          if (!info?.livePlayerInfo?.isChatConnected || !(info.nBroadNo > 0 && info.szBjId)) return false;
          link.click();
          return true;
        })()
        """;

    public async Task OpenAsync(WebViewProfileService profiles)
    {
        try
        {
            var environment = await profiles.GetEnvironmentAsync(slot.Configuration.ProfileGroup);
            if (_disposed) return;
            await Browser.EnsureCoreWebView2Async(environment);
            if (_disposed) return;
            var core = Browser.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NavigationStarting += (_, e) => e.Cancel = e.Uri != _popupUrl;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.WindowCloseRequested += (_, _) => Fail();
            core.ProcessFailed += (_, _) => Fail();
            core.NavigationCompleted += (_, e) => _loaded.TrySetResult(e.IsSuccess);

            slot.ChatPopupRequested += AttachPopup;
            // NavigationCompleted can precede SOOP joining chat by several seconds.
            // Opening before that point makes the player close the popup immediately.
            var clicked = false;
            for (var attempt = 0; attempt < 60 && !_disposed && _popupUrl == null; attempt++)
            {
                clicked = await slot.Browser.CoreWebView2.ExecuteScriptAsync(RequestPopup) == "true";
                if (clicked) break;
                await Task.Delay(250);
            }
            if (_disposed) return;
            if ((clicked || _popupUrl != null) && await _loaded.Task.WaitAsync(TimeSpan.FromSeconds(12)))
            {
                for (var attempt = 0; attempt < 20 && !_disposed; attempt++)
                {
                    if (await core.ExecuteScriptAsync("""
                        !!(window.isChatPopup && window.liveView?.Chat && window.opener?.popChat === window.liveView
                           && document.getElementById('chat_area') && !document.querySelector('video, audio'))
                        """) == "true")
                    {
                        Ready = true;
                        return;
                    }
                    await Task.Delay(200);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Chat slot {slot.SlotId}: {ex.Message}");
        }
        finally
        {
            slot.ChatPopupRequested -= AttachPopup;
        }
        Fail();
    }

    private void AttachPopup(CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (_disposed || _popupUrl != null) return;
        if (!source.MatchesPopup(e.Uri))
        {
            _loaded.TrySetResult(false);
            return;
        }
        try
        {
            _popupUrl = e.Uri;
            e.NewWindow = Browser.CoreWebView2;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Chat popup for slot {slot.SlotId}: {ex.Message}");
            _loaded.TrySetResult(false);
        }
    }

    private void Fail()
    {
        if (!_disposed) Browser.Dispatcher.InvokeAsync(() =>
        {
            if (!_disposed) Failed?.Invoke();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        slot.ChatPopupRequested -= AttachPopup;
        _loaded.TrySetResult(false);
        Browser.Dispose();
    }
}
