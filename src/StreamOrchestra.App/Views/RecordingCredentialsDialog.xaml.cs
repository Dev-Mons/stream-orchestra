using System.Windows;

namespace StreamOrchestra.App.Views;

public partial class RecordingCredentialsDialog : Window
{
    public RecordingCredentialsDialog(string? username, bool allowPublicRecording = false,
        bool allowExplorer = false)
    {
        InitializeComponent();
        if (allowPublicRecording) PublicRecordingButton.Visibility = Visibility.Visible;
        if (allowExplorer) ExplorerOption.Visibility = Visibility.Visible;
        UsernameTextBox.Text = username ?? "";
        Loaded += (_, _) =>
        {
            if (allowExplorer) ExplorerOption.Children[0].Focus();
            else if (string.IsNullOrWhiteSpace(UsernameTextBox.Text))
            {
                UsernameTextBox.Focus();
            }
            else
            {
                PasswordBox.Focus();
            }
        };
    }

    public string? Username { get; private set; }

    public string Password { get; private set; } = "";

    internal bool UseExplorer { get; private set; }

    private void ExplorerButton_Click(object sender, RoutedEventArgs e)
    {
        PasswordBox.Clear();
        UseExplorer = true;
        DialogResult = true;
    }

    private void PublicRecordingButton_Click(object sender, RoutedEventArgs e)
    {
        PasswordBox.Clear();
        DialogResult = true;
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UsernameTextBox.Text) || string.IsNullOrEmpty(PasswordBox.Password))
        {
            DarkMessageDialog.Show(this, "SOOP ID와 비밀번호를 모두 입력해 주세요.", "계정 확인");
            return;
        }

        Username = UsernameTextBox.Text.Trim();
        Password = PasswordBox.Password;
        PasswordBox.Clear();
        DialogResult = true;
    }
}
