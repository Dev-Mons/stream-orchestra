using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class AddRecordingDialog : Window
{
    public AddRecordingDialog(string? suggestedUrl, string? outputFolder = null, bool allowExplorer = false)
    {
        InitializeComponent();
        if (allowExplorer) ExplorerCheckBox.Visibility = Visibility.Visible;
        FolderPath.Text = outputFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var start = DateTimeOffset.Now.AddMinutes(10);
        StartTime.Text = start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        EndTime.Text = start.AddHours(2).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        UtcOffset.Text = start.ToString("zzz", CultureInfo.InvariantCulture);
        StartMode.SelectionChanged += (_, _) => UpdateMode();
        StreamUrlTextBox.TextChanged += (_, _) => UpdateMode();
        StreamUrlTextBox.Text = suggestedUrl ?? "";
        Loaded += (_, _) =>
        {
            StreamUrlTextBox.Focus();
            StreamUrlTextBox.SelectAll();
        };
    }

    public string StreamUrl { get; private set; } = "";

    public string QualityId { get; private set; } = "best";

    public string? Username { get; private set; }

    public string? Password { get; private set; }

    public RecordingSchedule? Schedule { get; private set; }
    public bool RequiresCredentials => SubscriberRecordingCheckBox.IsChecked == true;
    internal bool UseExplorer => StartMode.SelectedIndex == 0 && RequiresCredentials && ExplorerCheckBox.IsChecked == true;

    private void SubscriberRecordingCheckBox_Changed(object sender, RoutedEventArgs e) => UpdateMode();

    private void UpdateMode()
    {
        var manual = StartMode.SelectedIndex == 0;
        SchedulePanel.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        ManualHint.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        TimedPanel.Visibility = StartMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        WaitPanel.Visibility = StartMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        CredentialsPanel.Visibility = manual && RequiresCredentials
            ? Visibility.Visible
            : Visibility.Collapsed;
        DirectLogin.Visibility = UseExplorer ? Visibility.Collapsed : Visibility.Visible;
        if (UseExplorer) PasswordBox.Clear();
        LoginHint.Text = UseExplorer
            ? "왼쪽 SOOP 탐색에서 이 방송을 볼 수 있는 계정으로 로그인하세요."
            : "직접 로그인할 때는 SOOP 계정을 입력하세요. 비밀번호는 저장하지 않습니다.";
        Submit.Content = manual ? "녹화 목록에 추가" : "예약 추가";
        if (manual) return;
        PasswordBox.Clear();
        var id = SoopChannel.Id(new StreamNavigationService().NormalizeUrl(StreamUrlTextBox.Text));
        ScheduleHint.Text = $"채널 {id ?? "(주소 확인 필요)"} · 방송 번호와 무관하게 현재 라이브를 30초마다 확인합니다. " +
            "앱 재실행 후에는 예약을 직접 재개하세요." +
            (RequiresCredentials ? " 예약 추가 후 ‘인증 후 재개’를 눌러 로그인하세요." : "");
    }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "예약 저장 폴더", InitialDirectory = FolderPath.Text };
        if (dialog.ShowDialog(this) == true) FolderPath.Text = dialog.FolderName;
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var error = ReadInput(DateTimeOffset.UtcNow);
        if (error == null) DialogResult = true;
        else DarkMessageDialog.Show(this, error, "녹화 설정 확인", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    internal string? ReadInput(DateTimeOffset now)
    {
        var url = new StreamNavigationService().NormalizeUrl(StreamUrlTextBox.Text);
        if (!SoopRecordingService.IsSupportedSoopUrl(url))
        {
            StreamUrlTextBox.Focus();
            return "유효한 SOOP 방송 주소를 입력해 주세요.";
        }

        Schedule = null;
        if (StartMode.SelectedIndex != 0)
        {
            if (SoopChannel.Id(url) is not { } id) return "예약할 SOOP 채널의 방송 주소를 입력해 주세요.";
            url = SoopChannel.Play(id);
            if (!Path.IsPathFullyQualified(FolderPath.Text)) return "예약 저장 폴더를 선택해 주세요.";
            if (StartMode.SelectedIndex == 1)
            {
                bool Parse(string text, out DateTimeOffset instant) => DateTimeOffset.TryParseExact(
                    $"{text.Trim()} {UtcOffset.Text.Trim()}", "yyyy-MM-dd HH:mm zzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out instant);
                if (!Parse(StartTime.Text, out var start) || !Parse(EndTime.Text, out var end))
                    return "시각은 2026-12-31 19:30 형식, 시간대는 +09:00 형식으로 입력해 주세요.";
                if (start <= now || end <= start) return "시작은 현재 이후, 종료는 시작 이후로 지정해 주세요.";
                Schedule = new(start, end, null, FolderPath.Text);
            }
            else
            {
                var schedule = new RecordingSchedule(null, null,
                    int.TryParse(MaxMinutes.Text, out var minutes) ? minutes : null, FolderPath.Text);
                if (!schedule.IsValid)
                    return $"최대 녹화 길이는 1분부터 {RecordingSchedule.MaximumMinutes:N0}분(7일)까지 정수로 입력해 주세요.";
                Schedule = schedule;
            }
        }
        if (UseExplorer && !ExplorerLiveStream.Supports(url))
            return "탐색 프로필로 녹화하려면 SOOP 라이브 방송 주소를 입력해 주세요.";
        var useCredentials = Schedule == null && RequiresCredentials && !UseExplorer;
        var username = UsernameTextBox.Text.Trim();
        var password = PasswordBox.Password;
        if (useCredentials && (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)))
        {
            return "이 방송을 볼 수 있는 SOOP 계정의 ID와 비밀번호를 모두 입력해 주세요.";
        }

        StreamUrl = url;
        QualityId = (QualityComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "best";
        Username = useCredentials ? username : null;
        Password = useCredentials ? password : null;
        PasswordBox.Clear();
        return null;
    }
}
