using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Views;

public partial class MixerWindow : Window
{
    private readonly Func<PlaybackSettings> current;
    private readonly Action<PlaybackSettings> update;
    private readonly List<Action> refreshRows = [];
    private bool refreshing = true;
    private static readonly int[] Gains = [0, 10, 15, 20];
    private static readonly string?[] Pins = [null, "q1440", "original", "hd4k", "hd", "sd"];
    private static readonly int[] Widths = [160, 120, 48, 48, 56, 44, 44, 76, 44, 92, 224];

    internal MixerWindow(IEnumerable<StreamSlotView> slots, Func<PlaybackSettings> current,
        Action<PlaybackSettings> update, Action<StreamSlotView, ChannelSettings> change,
        Func<StreamSlotView, bool> visible, Func<int?> selected)
    {
        this.current = current;
        this.update = update;
        InitializeComponent();
        BackgroundGain.ItemsSource = new[] { "선택만 듣기", "배경 10%", "배경 15%", "배경 20%" };
        Preset.ItemsSource = new[] { "일괄 적용", "최고   1440p / 1080p", "균형   1080p / 720p",
            "절전   1080p / 540p", "16화면 저부하   720p / 360p" };
        var cellText = (Style)FindResource("Mixer.CellText");
        var volumeStyle = (Style)FindResource("Slider.CompactVolume");
        var checkStyle = (Style)FindResource("CheckBox.Compact");
        var comboStyle = (Style)FindResource("ComboBox.Compact");
        var secondary = (Brush)FindResource("Brush.Text.Secondary");
        var card = (Brush)FindResource("Brush.Surface.Card");
        var alternate = (Brush)FindResource("Brush.Surface.RowAlt");
        var selection = (Brush)FindResource("Brush.Surface.Selected");
        string[] labels = ["방송", "설정 음량", "설정", "출력", "음소거", "솔로", "고정", "그룹", "대표", "화질 고정", "적용 결과"];
        var header = Row(labels.Select(label => new TextBlock
        {
            Style = cellText, Text = label, FontWeight = FontWeights.SemiBold, Foreground = secondary
        }).ToArray());
        header.Background = (Brush)FindResource("Brush.Surface.Panel");
        Rows.Children.Add(header);
        foreach (var slot in slots)
        {
            var title = new TextBlock { Style = cellText };
            var slider = new Slider
            {
                Style = volumeStyle, Maximum = 100, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true
            };
            var setting = new TextBlock { Style = cellText, Foreground = secondary };
            var output = new TextBlock { Style = cellText, FontWeight = FontWeights.SemiBold };
            var muted = new CheckBox { Style = checkStyle };
            var solo = new CheckBox { Style = checkStyle };
            var pin = new CheckBox { Style = checkStyle };
            var group = new ComboBox
            {
                Style = comboStyle, ItemsSource = Enumerable.Range(0, 17).Select(n => n == 0 ? "없음" : $"{n}")
            };
            var leader = new CheckBox { Style = checkStyle };
            var quality = new ComboBox
            {
                Style = comboStyle, ItemsSource = new[] { "정책", "1440p", "1080p", "720p", "540p", "360p" }
            };
            var result = new TextBlock { Style = cellText, Foreground = secondary };
            var row = Row(title, slider, setting, output, muted, solo, pin, group, leader, quality, result);
            var background = Rows.Children.Count % 2 == 1 ? card : alternate;
            Rows.Children.Add(row);
            slider.ValueChanged += (_, _) => { if (!refreshing) slot.SetVolumePercentSilently((int)slider.Value); };
            muted.Click += (_, _) => slot.SetMuted(muted.IsChecked == true);
            solo.Click += (_, _) => update(current() with { SoloId = solo.IsChecked == true ? slot.SlotId : null });
            pin.Click += (_, _) => change(slot, slot.Channel with { Pinned = pin.IsChecked == true });
            leader.Click += (_, _) => change(slot, slot.Channel with { Representative = leader.IsChecked == true });
            group.SelectionChanged += (_, _) =>
            {
                if (!refreshing) change(slot, slot.Channel with { Group = group.SelectedIndex, Representative = false });
            };
            quality.SelectionChanged += (_, _) =>
            {
                if (!refreshing && quality.SelectedIndex >= 0)
                    change(slot, slot.Channel with { QualityPin = Pins[quality.SelectedIndex] });
            };
            refreshRows.Add(() =>
            {
                row.Visibility = visible(slot) ? Visibility.Visible : Visibility.Collapsed;
                row.Background = selected() == slot.SlotId ? selection : background;
                var name = $"{slot.SlotId} · {slot.CurrentStreamName}";
                if (title.Text != name)
                {
                    title.Text = name;
                    title.ToolTip = name;
                    AutomationProperties.SetName(slider, $"{name} 볼륨");
                    AutomationProperties.SetName(muted, $"{name} 음소거");
                    AutomationProperties.SetName(solo, $"{name} 솔로");
                    AutomationProperties.SetName(pin, $"{name} 소리 고정");
                    AutomationProperties.SetName(group, $"{name} 그룹");
                    AutomationProperties.SetName(leader, $"{name} 그룹 대표");
                    AutomationProperties.SetName(quality, $"{name} 화질 고정");
                }
                slider.Value = slot.ConfiguredVolume;
                setting.Text = $"{slot.ConfiguredVolume}%";
                output.Text = $"{slot.EffectiveVolume}%";
                muted.IsChecked = slot.IsMuted;
                solo.IsChecked = current().SoloId == slot.SlotId;
                pin.IsChecked = slot.Channel.Pinned;
                group.SelectedIndex = slot.Channel.Group;
                leader.IsEnabled = slot.Channel.Group != 0;
                leader.IsChecked = slot.Channel.Representative;
                quality.SelectedIndex = Array.IndexOf(Pins, slot.Channel.QualityPin);
                result.Text = slot.Quality.Current?.Message ?? "—";
                result.ToolTip = result.Text;
            });
        }
        Refresh();
    }

    private static Grid Row(params FrameworkElement[] cells)
    {
        var grid = new Grid { Height = 38, Margin = new Thickness(0, 0, 0, 2) };
        for (int i = 0; i < cells.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Widths[i]) });
            var cell = cells[i];
            cell.VerticalAlignment = VerticalAlignment.Center;
            cell.Margin = new Thickness(4, 0, 4, 0);
            if (cell is CheckBox) cell.HorizontalAlignment = HorizontalAlignment.Center;
            if (cell is TextBlock text && i > 0 && i < cells.Length - 1) text.TextAlignment = TextAlignment.Center;
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return grid;
    }

    internal void Refresh()
    {
        refreshing = true;
        var settings = current();
        Global.IsChecked = settings.GlobalMute;
        Follow.IsChecked = settings.FollowSelection;
        BackgroundGain.IsEnabled = settings.FollowSelection;
        BackgroundGain.SelectedIndex = Array.IndexOf(Gains, settings.BackgroundPercent);
        MuteNew.IsChecked = settings.MuteNew;
        Preset.SelectedIndex = (int)settings.Preset;
        foreach (var refresh in refreshRows) refresh();
        refreshing = false;
    }

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (refreshing) return;
        update(current() with
        {
            GlobalMute = Global.IsChecked == true,
            FollowSelection = Follow.IsChecked == true,
            BackgroundPercent = Gains[BackgroundGain.SelectedIndex],
            MuteNew = MuteNew.IsChecked == true,
            Preset = (QualityPreset)Preset.SelectedIndex
        });
    }
}
