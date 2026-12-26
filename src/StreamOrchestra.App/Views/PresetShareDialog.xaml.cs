using System.IO;
using System.Windows;
using Microsoft.Win32;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class PresetShareDialog : Window
{
    private readonly IReadOnlyList<WorkspacePreset> existing;
    private readonly IReadOnlyList<LayoutPreset> knownLayouts;
    private PresetPreview? preview;
    private string? exportCode;
    internal PresetImport? Confirmed { get; private set; }

    internal PresetShareDialog(IReadOnlyList<WorkspacePreset> existing, IReadOnlyList<LayoutPreset> knownLayouts,
        IReadOnlyList<PreparedWorkspace>? sources = null)
    {
        InitializeComponent();
        this.existing = existing;
        this.knownLayouts = knownLayouts;
        if (sources != null)
        {
            Title = "프리셋 공유";
            Hint.Text = "SOOP 채널 ID와 화면 위치만 공유합니다. 복사 전에 공개할 채널을 확인하세요.";
            CodeLabel.Visibility = ImportOptions.Visibility = Confirm.Visibility = Visibility.Collapsed;
            ExportSource.Visibility = Copy.Visibility = Visibility.Visible;
            Code.IsReadOnly = true;
            FileAction.Content = "JSON 파일 저장…";
            Cancel.Content = "닫기";
            ExportSource.ItemsSource = sources;
            ExportSource.SelectionChanged += (_, _) => RefreshExport();
            ExportSource.SelectedIndex = 0;
            return;
        }
        Code.TextChanged += (_, _) => RefreshImport();
        LocalName.TextChanged += (_, _) =>
        {
            Overwrite.IsChecked = false;
            UpdateConfirmation();
        };
        Overwrite.Click += (_, _) => UpdateConfirmation();
        ApplyNow.Click += (_, _) => UpdateConfirmation();
        Loaded += (_, _) => Code.Focus();
        RefreshImport();
    }

    private void RefreshExport()
    {
        if (ExportSource.SelectedItem is not PreparedWorkspace source) return;
        var result = PresetShareService.Export(source.Layout, source.Workspace);
        exportCode = result.Code;
        Code.Text = exportCode;
        Copy.IsEnabled = FileAction.IsEnabled = result.Preview.CanApply;
        Render(result.Preview);
    }

    private void RefreshImport()
    {
        Overwrite.IsChecked = false;
        preview = string.IsNullOrWhiteSpace(Code.Text) ? null : PresetShareService.Preview(Code.Text, knownLayouts);
        Render(preview);
        UpdateConfirmation();
    }

    private void Render(PresetPreview? data)
    {
        Status.Text = "";
        Diagram.Content = null;
        Channels.ItemsSource = null;
        Issues.Text = "";
        Summary.Text = "미리 보기";
        if (data == null) return;
        var count = data.Slots.Count(s => s.ChannelId != null);
        Summary.Text = $"미리 보기 · {data.Slots.Count}칸 · 채널 {count}개 · 빈 칸 {data.Slots.Count - count}개";
        Channels.ItemsSource = data.Slots.Select(s =>
            $"{s.SlotId}번 · {s.ChannelId ?? "빈 칸"}\n왼쪽 {s.Left:P1}   위 {s.Top:P1}   크기 {s.Width:P1} × {s.Height:P1}");
        Issues.Text = string.Join(Environment.NewLine, data.Errors.Concat(data.Warnings));
        if (!data.CanApply)
        {
            Status.Text = "오류를 확인하세요. 이 코드는 사용할 수 없습니다.";
            return;
        }
        Diagram.Content = LayoutPreviewBuilder.Build(data.Layout("preview", "미리 보기"), double.NaN, double.NaN, true);
        if (Issues.Text.Length == 0) Issues.Text = "채널 ID와 배치를 확인했습니다.";
    }

    private void UpdateConfirmation()
    {
        var matches = PresetImportService.Matches(existing, LocalName.Text);
        Overwrite.Visibility = matches.Length == 1 ? Visibility.Visible : Visibility.Collapsed;
        Rename.IsEnabled = matches.Length > 0;
        Conflict.Text = matches.Length switch
        {
            0 => "",
            1 => "덮어쓰기를 선택하거나 새 이름을 입력하세요.",
            _ => "같은 이름이 여러 개입니다. 새 이름을 입력하세요."
        };
        Confirm.Content = ApplyNow.IsChecked == true ? "저장 및 적용" : "저장만";
        Confirm.IsEnabled = preview?.CanApply == true && !string.IsNullOrWhiteSpace(LocalName.Text) &&
            (matches.Length == 0 || matches.Length == 1 && Overwrite.IsChecked == true);
    }

    private void Rename_Click(object sender, RoutedEventArgs e) =>
        LocalName.Text = PresetImportService.NewName(existing, LocalName.Text);

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        UpdateConfirmation();
        if (!Confirm.IsEnabled || preview == null) return;
        var matches = PresetImportService.Matches(existing, LocalName.Text);
        Confirmed = new(preview, LocalName.Text.Trim(), matches.SingleOrDefault()?.Id);
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(exportCode)) return;
        try
        {
            Clipboard.SetText(exportCode);
            Status.Text = "공유 코드를 복사했습니다.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Code.SelectAll();
            Code.Focus();
            Status.Text = "클립보드가 사용 중입니다. Ctrl+C로 복사하세요.";
        }
    }

    private void File_Click(object sender, RoutedEventArgs e)
    {
        const string filter = "JSON 파일 (*.json)|*.json";
        try
        {
            if (exportCode != null)
            {
                var save = new SaveFileDialog { Filter = filter, FileName = "stream-orchestra.json" };
                if (save.ShowDialog(this) != true || exportCode.Length == 0) return;
                File.WriteAllText(save.FileName, exportCode);
                Status.Text = "공유 파일을 저장했습니다.";
            }
            else
            {
                var open = new OpenFileDialog { Filter = filter };
                if (open.ShowDialog(this) != true) return;
                Code.Clear();
                Code.Text = PresetShareService.ReadFile(open.FileName);
                if (string.IsNullOrWhiteSpace(Code.Text)) Status.Text = "파일이 비어 있습니다.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Status.Text = "파일을 처리할 수 없습니다. 64KB 이하 UTF-8 JSON과 접근 권한을 확인하세요.";
        }
    }
}
