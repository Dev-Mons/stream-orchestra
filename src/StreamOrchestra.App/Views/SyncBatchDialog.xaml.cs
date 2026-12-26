using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

internal sealed record SyncBatchSlot(int SlotId, string Name, string StreamKey, bool IsVisible, bool VisibleSoop);

public partial class SyncBatchDialog : Window
{
    private sealed record Row(SyncBatchSlot Slot, CheckBox Included,
        RadioButton Pin, TextBlock Detail);

    private readonly Func<SyncBatchSlot[]> _readSlots;
    private readonly List<Row> _rows = [];
    private readonly StreamSyncCoordinator _coordinator;
    private int? _originalReference;

    internal IEnumerable<int> EditableIds => _rows.Where(row => row.Included.IsEnabled).Select(row => row.Slot.SlotId);
    internal IEnumerable<int> SelectedIds => _rows.Where(row => row.Included.IsChecked == true).Select(row => row.Slot.SlotId);
    internal int? ReferenceId => _rows.FirstOrDefault(row => row.Pin.IsChecked == true)?.Slot.SlotId;

    internal SyncBatchDialog(Func<SyncBatchSlot[]> readSlots, StreamSyncCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        _readSlots = readSlots;
        _originalReference = coordinator.ReferenceSlotId;
        Automatic.IsChecked = _originalReference is null;
        var checkStyle = (Style)FindResource("CheckBox.Compact");
        var radioStyle = (Style)FindResource("RadioButton.Compact");
        var detailStyle = (Style)FindResource("Dialog.HelperText");
        var secondary = (Brush)FindResource("Brush.Text.Secondary");
        var disabled = (Brush)FindResource("Brush.Text.Disabled");
        var subtleBorder = (Brush)FindResource("Brush.Border.Subtle");
        var slots = readSlots().OrderByDescending(slot => slot.VisibleSoop).ThenBy(slot => slot.SlotId).ToList();
        var visibleEntries = slots.Where(slot => slot.IsVisible || coordinator.ContainsMember(slot.SlotId)).ToList();
        for (var i = 0; i < visibleEntries.Count; i++)
        {
            var slot = visibleEntries[i];
            var member = coordinator.ContainsMember(slot.SlotId);

            var eligible = slot.VisibleSoop;
            var category = !slot.IsVisible ? "화면 밖" : eligible ? "SOOP" :
                string.IsNullOrWhiteSpace(slot.StreamKey) ? "빈 칸 · 비대상" : "비SOOP · 비대상";
            var status = category + (member ? " · 포함됨" : "");
            var name = $"{slot.SlotId}번  {slot.Name}";
            var included = new CheckBox
            {
                Style = checkStyle,
                Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = slot.Name, IsChecked = member, IsEnabled = eligible || member
            };
            var pin = new RadioButton
            {
                Style = radioStyle, GroupName = Automatic.GroupName,
                Content = "기준 고정", IsChecked = _originalReference == slot.SlotId,
                IsEnabled = member, Visibility = eligible || member ? Visibility.Visible : Visibility.Collapsed
            };
            included.Checked += (_, _) => pin.IsEnabled = true;
            included.Unchecked += (_, _) =>
            {
                if (pin.IsChecked == true) Automatic.IsChecked = true;
                pin.IsEnabled = false;
            };

            AutomationProperties.SetName(included, $"{name} 싱크 그룹 포함");
            AutomationProperties.SetName(pin, $"{slot.SlotId}번 기준 고정");
            var header = new DockPanel();
            DockPanel.SetDock(pin, Dock.Right);
            header.Children.Add(pin);
            var label = new TextBlock
            {
                Text = status,
                Foreground = eligible || member ? secondary : disabled,
                FontSize = (double)FindResource("Font.Size.Caption"),
                Margin = new Thickness(8, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(label, Dock.Right);
            header.Children.Add(label);
            header.Children.Add(included);
            var detail = new TextBlock
            {
                Style = detailStyle, Margin = new Thickness(22, 4, 0, 0)
            };
            var panel = new StackPanel();
            panel.Children.Add(header);
            if (member || eligible) panel.Children.Add(detail);
            Rows.Children.Add(new Border
            {
                Child = panel,
                Padding = new Thickness(14, 10, 14, 10),
                BorderBrush = subtleBorder,
                BorderThickness = i < visibleEntries.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0)
            });
            _rows.Add(new Row(slot, included, pin, detail));
        }

        coordinator.StateChanged += RefreshDetails;
        Closed += (_, _) => coordinator.StateChanged -= RefreshDetails;
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        if (_originalReference != _coordinator.ReferenceSlotId)
        {
            if (ReferenceId == _originalReference) Automatic.IsChecked = true;
            _originalReference = _coordinator.ReferenceSlotId;
        }

        var state = _coordinator.CreateViewState();
        foreach (var row in _rows)
        {
            var member = state.Members.FirstOrDefault(item => item.SlotId == row.Slot.SlotId);
            var ready = member?.CanBeAudioReference ?? _coordinator.IsReferenceCandidate(row.Slot.SlotId);
            var condition = ready ? "정밀 시각 준비됨" : "정밀 시각 또는 재생 신호 대기";
            var evidence = member is null ? "" : $"{member.DetailText}\n";
            row.Detail.Text = $"{evidence}기준 조건 · {condition}";
        }

        var mode = _coordinator.IsAudioAlignmentEnabled ? "소리 정밀 보정 켜짐" : "소리 정밀 보정 꺼짐";
        ReferenceStatus.Text = $"{mode}   {_coordinator.ReferenceNotice}";
    }

    private void SelectVisible_Click(object sender, RoutedEventArgs e) => SelectVisible(true);
    private void ClearVisible_Click(object sender, RoutedEventArgs e) => SelectVisible(false);

    private void SelectVisible(bool selected)
    {
        foreach (var row in _rows.Where(row => row.Slot.VisibleSoop)) row.Included.IsChecked = selected;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        var current = _readSlots().ToDictionary(slot => slot.SlotId);
        if (_rows.Any(row => !current.TryGetValue(row.Slot.SlotId, out var slot) ||
                            row.Slot.VisibleSoop != slot.VisibleSoop || row.Slot.StreamKey != slot.StreamKey))
        {
            DarkMessageDialog.Show(this, "방송 목록이 바뀌었습니다. 창을 다시 열어 선택해 주세요.", Title);
            DialogResult = false;
            return;
        }

        DialogResult = true;
    }
}
