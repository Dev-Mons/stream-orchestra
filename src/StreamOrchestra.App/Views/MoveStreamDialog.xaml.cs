using System.Windows;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Views;

public partial class MoveStreamDialog : Window
{
    internal SlotRuntimeState SourceSlot { get; private set; }
    internal SlotRuntimeState TargetSlot { get; private set; }

    internal MoveStreamDialog(IReadOnlyList<SlotRuntimeState> slots, int? selected)
    {
        InitializeComponent();
        var sources = slots.Where(s => s.StreamUrl != "about:blank").ToList();
        SourceSlot = sources.FirstOrDefault(s => s.SlotId == selected) ?? sources.First();
        TargetSlot = slots.First(s => s != SourceSlot);
        FromSlot.ItemsSource = sources.Select(StreamBatchDialog.SlotLabel);
        FromSlot.SelectedIndex = sources.IndexOf(SourceSlot);
        FromSlot.SelectionChanged += (_, _) => RefreshTargets();
        SlotRuntimeState[] targets = [];
        ToSlot.SelectionChanged += (_, _) =>
        {
            if (ToSlot.SelectedIndex >= 0)
            {
                var target = targets[ToSlot.SelectedIndex];
                TargetSlot = target;
                var move = target.StreamUrl == "about:blank";
                Submit.Content = move ? "이동" : "교체";
                Result.Text = move
                    ? $"{SourceSlot.SlotId}번 방송을 {target.SlotId}번 빈 칸으로 옮깁니다."
                    : $"{SourceSlot.SlotId}번과 {target.SlotId}번 방송의 위치를 서로 바꿉니다.";
            }
        };
        Loaded += (_, _) => ToSlot.Focus();
        RefreshTargets();

        void RefreshTargets()
        {
            SourceSlot = sources[FromSlot.SelectedIndex];
            ToSlot.SelectedIndex = -1;
            targets = slots.Where(s => s != SourceSlot).OrderBy(s => s.StreamUrl != "about:blank").ToArray();
            ToSlot.ItemsSource = targets.Select(StreamBatchDialog.SlotLabel);
            ToSlot.SelectedIndex = 0;
        }
    }

    private void Submit_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
