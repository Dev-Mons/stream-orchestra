using System.Windows;
using System.Windows.Controls;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class StreamBatchDialog : Window
{
    private readonly StreamBatchService service = new();
    private readonly Func<BatchPlan, bool, CancellationToken, Task<IReadOnlyList<BatchFailure>>> execute;
    private BatchPlan plan = new(null, []);
    private CancellationTokenSource? running;
    private int opened;

    internal StreamBatchDialog(LayoutPreset? current, IReadOnlyList<SlotRuntimeState> visible,
        IReadOnlyList<LayoutPreset> saved, int? selectedId, string initialUrl, bool useSelected,
        Func<BatchPlan, bool, CancellationToken, Task<IReadOnlyList<BatchFailure>>> execute)
    {
        InitializeComponent();
        this.execute = execute;
        Target.Items.Add("자동 · 빈 칸부터 열고 최대 16칸까지 확장");
        foreach (var slot in visible)
        {
            var selected = selectedId == slot.SlotId;
            Target.Items.Add((selected ? "(선택한 칸)  " : "") + SlotLabel(slot));
            if (useSelected && selected) Target.SelectedIndex = Target.Items.Count - 1;
        }
        if (Target.SelectedIndex < 0) Target.SelectedIndex = 0;
        Addresses.Text = initialUrl;
        Addresses.TextChanged += (_, _) => Refresh();
        Target.SelectionChanged += (_, _) => Refresh();
        Confirm.Checked += (_, _) => UpdateSubmit();
        Confirm.Unchecked += (_, _) => UpdateSubmit();
        Loaded += (_, _) => { Addresses.Focus(); Addresses.SelectAll(); };
        Closing += (_, e) =>
        {
            if (running == null) return;
            e.Cancel = true;
            running.Cancel();
        };
        Refresh();

        void Refresh()
        {
            var rows = service.Parse(Addresses.Text);
            var count = rows.Count(r => r.Status == BatchStatus.Ready);
            Target.IsEnabled = visible.Count > 0 && count <= 1;
            if (!Target.IsEnabled) Target.SelectedIndex = 0;
            int? id = Target.SelectedIndex > 0 ? visible[Target.SelectedIndex - 1].SlotId : null;
            plan = service.Plan(rows, current, visible, saved, id);
            Confirm.IsChecked = false;
            Confirm.Visibility = plan.RequiresConfirmation ? Visibility.Visible : Visibility.Collapsed;
            Preview.ItemsSource = plan.Rows;
            Summary.Text = $"정상 {count}   ·   중복 {Count(BatchStatus.Duplicate)}   ·   잘못된 주소 {Count(BatchStatus.Invalid)}" +
                $"   ·   16칸 초과 {Count(BatchStatus.Overflow)}" + (count > 0 ? $"   |   {plan.Layout?.Name}" : "");
            Status.Text = count == 0 ? "" : $"정상 주소 {count}개만 엽니다.";
            if (plan.RequiresConfirmation)
                Status.Text = $"교체할 화면 {string.Join(", ", plan.Targets.Where(t => t.Replacing != null).Select(t => t.SlotId + "번"))}";
            UpdateSubmit();

            int Count(BatchStatus status) => rows.Count(r => r.Status == status);
        }
    }

    internal static string SlotLabel(SlotRuntimeState slot) =>
        $"{slot.SlotId}번 · {(slot.StreamUrl == "about:blank" ? "빈 칸" : slot.StreamName)}";

    private void UpdateSubmit()
    {
        Submit.IsEnabled = running == null && plan.Targets.Any() &&
            (!plan.RequiresConfirmation || Confirm.IsChecked == true) &&
            (RetryPanel.Visibility != Visibility.Visible || plan.Rows.All(r => r.Status == BatchStatus.Ready));
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (!Submit.IsEnabled) return;
        running = new();
        Submit.IsEnabled = Entry.IsEnabled = RetryPanel.IsEnabled = Confirm.IsEnabled = false;
        Cancel.Content = "중지";
        Status.Text = $"{plan.Targets.Count()}개를 여는 중…";
        try
        {
            var failures = await execute(plan, Confirm.IsChecked == true, running.Token);
            opened += plan.Targets.Count() - failures.Count;
            if (failures.Count != 0)
            {
                ShowFailures(failures);
                return;
            }
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
            return;
        }
        finally
        {
            running.Dispose();
            running = null;
            Entry.IsEnabled = RetryPanel.IsEnabled = Confirm.IsEnabled = true;
            Cancel.Content = opened > 0 || RetryPanel.IsVisible ? "닫기" : "취소";
            UpdateSubmit();
        }
        Close();
    }

    private void ShowFailures(IReadOnlyList<BatchFailure> failures)
    {
        Instructions.Text = $"{opened}개 열림 · 실패하거나 중지된 {failures.Count}개만 수정해 다시 시도하세요.";
        Entry.Visibility = Visibility.Collapsed;
        Confirm.Visibility = failures.Any(f => f.Replacing != null) ? Visibility.Visible : Visibility.Collapsed;
        RetryPanel.Visibility = Visibility.Visible;
        Submit.Content = "다시 시도";
        Corrections.Children.Clear();
        var edits = new List<TextBox>();
        foreach (var failure in failures)
        {
            var replacement = failure.Replacing is { } old ? $" · 교체 대상 {old.StreamName} ({old.StreamUrl})" : "";
            Corrections.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Dialog.FieldLabel"),
                Foreground = (System.Windows.Media.Brush)FindResource("Brush.Text.Warning"),
                Text = $"{failure.SlotId}번 · {failure.Error}{replacement}"
            });
            var edit = new TextBox
            {
                Style = (Style)FindResource("TextBox.Default"),
                Text = failure.Url,
                Margin = new Thickness(0, 0, 0, 12)
            };
            System.Windows.Automation.AutomationProperties.SetName(edit, $"{failure.SlotId}번 주소");
            edits.Add(edit);
            Corrections.Children.Add(edit);
            edit.TextChanged += (_, _) => RefreshRetry();
        }
        RefreshRetry();

        void RefreshRetry()
        {
            plan = service.Retry(failures, edits.Select(edit => edit.Text).ToArray());
            Confirm.IsChecked = false;
            Status.Text = plan.Rows.Any(r => r.Status != BatchStatus.Ready)
                ? "중복되거나 잘못된 주소를 확인하세요." : "같은 칸에 다시 엽니다.";
            UpdateSubmit();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (running == null) Close();
        else running.Cancel();
    }
}
