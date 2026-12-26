using System.Windows;
using System.Windows.Controls;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class ChatPanel : UserControl
{
    private sealed record Channel(StreamSlotView Slot, string Url, string Label);
    private readonly Dictionary<StreamSlotView, ChatSession> _sessions = [];
    private readonly Dictionary<StreamSlotView, string> _failedSources = [];
    private Channel[] _channels = [];
    private StreamSlotView? _selected;
    private StreamSlotView? _pinned;
    private WebViewProfileService? _profiles;
    private bool _updating;

    public ChatPanel() => InitializeComponent();

    internal event Action? CloseRequested;
    private Channel? Current => Tabs.SelectedItem as Channel;

    internal void Refresh(WebViewProfileService profiles, IEnumerable<StreamSlotView> slots, StreamSlotView? selected)
    {
        _profiles = profiles;
        _selected = selected;
        var channels = slots.Select(s => new Channel(s, s.CurrentUrl,
            $"{s.SlotId} · {s.ProfileGroupId} · {s.CurrentStreamName}")).ToArray();
        foreach (var old in _channels)
        {
            if (channels.Any(c => c.Slot == old.Slot && c.Url == old.Url)) continue;
            RemoveSession(old.Slot);
            _failedSources.Remove(old.Slot);
            if (_pinned == old.Slot) _pinned = null;
        }

        SelectChannel(channels);
    }

    internal void InvalidateSource(StreamSlotView slot) => RemoveSession(slot);

    internal void Reset()
    {
        foreach (var slot in _sessions.Keys.ToArray()) RemoveSession(slot);
        _failedSources.Clear();
        _selected = _pinned = null;
        _channels = [];
        Tabs.ItemsSource = null;
    }

    private void RemoveSession(StreamSlotView slot)
    {
        if (!_sessions.Remove(slot, out var session)) return;
        Pages.Children.Remove(session.Browser);
        session.Dispose();
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || Current == null) return;
        _pinned = Current.Slot;
        ShowCurrent();
    }

    private void Follow_Click(object sender, RoutedEventArgs e)
    {
        _pinned = null;
        SelectChannel(_channels);
    }

    private void SelectChannel(Channel[] channels)
    {
        _updating = true;
        if (!_channels.SequenceEqual(channels)) Tabs.ItemsSource = _channels = channels;
        Tabs.SelectedItem = _channels.FirstOrDefault(c => c.Slot == (_pinned ?? _selected)) ??
            _channels.FirstOrDefault();
        _updating = false;
        ShowCurrent();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        _pinned = Current?.Slot;
        ShowCurrent();
    }

    private void ClosePanel_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (Current is not { } channel) return;
        _failedSources.Remove(channel.Slot);
        ShowCurrent();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Current == null) return;
        try { Clipboard.SetText(Current.Url); Copy.Content = "복사됨"; }
        catch (System.Runtime.InteropServices.COMException) { Copy.Content = "다시 복사"; }
    }

    private void ShowCurrent()
    {
        var selected = (Style)FindResource("ChatMode.Selected");
        var normal = (Style)FindResource("ChatMode");
        Follow.Style = _pinned == null ? selected : normal;
        Pin.Style = _pinned != null ? selected : normal;
        Pin.IsEnabled = Current != null;
        foreach (var (slot, session) in _sessions)
            session.Browser.Visibility = slot == Current?.Slot && session.Ready ? Visibility.Visible : Visibility.Collapsed;

        if (Current is not { } channel)
        {
            ShowNotice("방송을 열면 이곳에서 채팅을 볼 수 있습니다.");
            return;
        }
        Tabs.ScrollIntoView(channel);
        if (SoopChat.FromPlayer(channel.Url) is not { } source)
        {
            ShowNotice("이 방송은 채팅 분리를 지원하지 않습니다. 방송 주소를 복사해 원본 페이지에서 채팅을 확인하세요.", copy: true);
            return;
        }
        if (_failedSources.GetValueOrDefault(channel.Slot) == channel.Url)
        {
            ShowNotice("SOOP 채팅 팝업을 열 수 없습니다. 원본 방송에서 채팅 설정의 ‘채팅 팝업’을 확인하세요.",
                copy: true, retry: true);
            return;
        }
        if (_sessions.TryGetValue(channel.Slot, out var existing))
        {
            if (existing.Ready) Notice.Visibility = Visibility.Collapsed;
            else ShowNotice("채팅을 여는 중입니다…");
            return;
        }
        if (!channel.Slot.HasNavigated ||
            !string.Equals(channel.Slot.Browser.Source?.ToString(), channel.Url, StringComparison.OrdinalIgnoreCase))
        {
            ShowNotice("방송이 열린 후 채팅을 사용할 수 있습니다.", copy: true);
            return;
        }
        ShowNotice("채팅을 여는 중입니다…");
        _ = OpenAsync(channel, source);
    }

    private async Task OpenAsync(Channel channel, SoopChat source)
    {
        var slot = channel.Slot;
        var session = new ChatSession(slot, source);
        _sessions.Add(slot, session);
        Pages.Children.Add(session.Browser);
        session.Failed += () =>
        {
            if (_sessions.GetValueOrDefault(slot) != session) return;
            _failedSources[slot] = channel.Url;
            RemoveSession(slot);
            if (Current?.Slot == slot) ShowCurrent();
        };
        await session.OpenAsync(_profiles!);
        if (session.Ready && Current?.Slot == slot && _sessions.GetValueOrDefault(slot) == session)
            ShowCurrent();
    }

    private void ShowNotice(string text, bool copy = false, bool retry = false)
    {
        Message.Text = text;
        Copy.Content = "방송 주소 복사";
        Copy.Visibility = copy ? Visibility.Visible : Visibility.Collapsed;
        Retry.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        Notice.Visibility = Visibility.Visible;
    }
}
