using System.Windows;
using System.Windows.Input;

namespace StreamOrchestra.App;

public partial class MainWindow
{
    private void ToggleChat_Click(object sender, RoutedEventArgs e)
    {
        if (Chat.Visibility == Visibility.Visible)
        {
            CloseChat();
            return;
        }

        ExplorerHost.Visibility = Visibility.Collapsed;
        Chat.Visibility = Visibility.Visible;
        UpdateSidebar();
        RefreshChat();
        Chat.Follow.Focus();
    }

    private void CloseChat()
    {
        HideChat();
        UpdateSidebar();
        var target = ToggleChatButton.IsVisible ? ToggleChatButton : ToggleExplorerButton;
        FocusManager.SetFocusedElement(this, target.IsVisible ? target : SyncAudioAlignmentCheckBox);
    }

    private void HideChat()
    {
        Chat.Visibility = Visibility.Collapsed;
        Chat.Reset();
        ExplorerHost.Visibility = Visibility.Visible;
    }

    private void RefreshChat()
    {
        if (!_closed && Chat.Visibility == Visibility.Visible)
            Chat.Refresh(_profileService, GetVisibleSlotViews().Where(s => s.CurrentUrl != "about:blank"), _selectedSlot);
    }
}
