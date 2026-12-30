using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[CollectionDefinition("Recording schedule windows", DisableParallelization = true)]
public sealed class RecordingScheduleWindowCollection;

[Collection("Recording schedule windows")]
public sealed class RecordingScheduleWindowTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly RecordingClock _clock = new();
    private RecordingCatalogStorageService Storage => new(_folder.FullName);
    private RecordingToolService Tools => new(toolsFolder: _folder.FullName);
    private const string Url = "https://play.sooplive.com/sample";
    private const string Secret = "never-on-disk-3288";
    private int _lookups;

    private RecordingWindow ShowWindow(bool live = false) =>
        TestWindowHost.ShowHidden(new RecordingWindow(null, Storage, _folder.FullName, _ => true, Tools,
            clock: _clock, lookup: (channel, _) =>
            {
                _lookups++;
                return Task.FromResult<string?>(live ? SoopChannel.Play(channel) + "/99" : null);
            }));

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Click(RecordingWindow window, string action)
    {
        window.UpdateLayout();
        var button = Descendants<Button>(window.SelectedDetailHost)
            .Single(b => b.IsVisible && Equals(b.Content, action));
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [Fact]
    public Task ScheduleDialogValidatesModeZoneFolderAndCredentials() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var dialog = TestWindowHost.ShowHidden(new AddRecordingDialog(Url + "/123?x=1", _folder.FullName));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(0, dialog.StartMode.SelectedIndex);
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.Null(dialog.Schedule);
                dialog.SubscriberRecordingCheckBox.IsChecked = true;
                dialog.PasswordBox.Password = Secret;
                dialog.StartMode.SelectedIndex = 1;
                Assert.True(dialog.TimedPanel.IsVisible);
                Assert.False(dialog.CredentialsPanel.IsVisible);
                Assert.Equal("", dialog.PasswordBox.Password);
                dialog.QualityComboBox.SelectedIndex = 2;
                dialog.StartTime.Text = "2026-12-26 08:35";
                dialog.EndTime.Text = "2026-12-26 10:00";
                dialog.UtcOffset.Text = "+25:00";
                Assert.NotNull(dialog.ReadInput(_clock.GetUtcNow()));
                dialog.UtcOffset.Text = "+09:00";
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.Equal("720", dialog.QualityId);
                Assert.Equal(Url, dialog.StreamUrl);
                Assert.Null(dialog.Password);
                Assert.True(dialog.RequiresCredentials);
                Assert.Equal(_folder.FullName, dialog.Schedule!.OutputFolder);
                Assert.Contains("UTC+09:00", dialog.Schedule.Description);
                Assert.Equal(TimeSpan.FromHours(9), dialog.Schedule.StartAt!.Value.Offset);
                dialog.EndTime.Text = dialog.StartTime.Text;
                Assert.NotNull(dialog.ReadInput(_clock.GetUtcNow()));
                dialog.StartMode.SelectedIndex = 2;
                Assert.True(dialog.WaitPanel.IsVisible);
                dialog.MaxMinutes.Text = "0";
                Assert.NotNull(dialog.ReadInput(_clock.GetUtcNow()));
                dialog.MaxMinutes.Text = "75";
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.Equal(75, dialog.Schedule!.MaxMinutes);
            }
            finally { dialog.Close(); }
        });

    [Fact]
    public Task WaitDurationInputRejectsMoreThanSevenDays() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var dialog = TestWindowHost.ShowHidden(new AddRecordingDialog(Url, _folder.FullName));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                dialog.StartMode.SelectedIndex = 2;
                foreach (var valid in new[] { "1", "10080" })
                {
                    dialog.MaxMinutes.Text = valid;
                    Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                    Assert.True(dialog.Schedule!.IsValid);
                }
                foreach (var invalid in new[] { "10081", "15372287", "2147483647", "2147483648" })
                {
                    dialog.MaxMinutes.Text = invalid;
                    Assert.NotNull(dialog.ReadInput(_clock.GetUtcNow()));
                    Assert.Null(dialog.Schedule);
                }
            }
            finally { dialog.Close(); }
        });

    [Fact]
    public Task SavedScheduleOnlyPollsAfterResumeAndCancelSurvivesReload() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            File.WriteAllText(Tools.ManagedExecutablePath, "");
            File.WriteAllText(Tools.ManagedFfmpegPath, "");
            var path = Path.Combine(_folder.FullName, "dedicated");
            var window = ShowWindow();
            var dialog = TestWindowHost.ShowHidden(new AddRecordingDialog(Url, path));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                dialog.StartMode.SelectedIndex = 2;
                dialog.QualityComboBox.SelectedIndex = 2;
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.True(window.AddSchedule(dialog));
                Assert.False(window.AddSchedule(dialog));
                await window.CheckSchedulesAsync();
                Assert.Equal(1, _lookups);
                Assert.Single(window.RecordingListBox.Items);
                window.Close();

                window = ShowWindow();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var session = Assert.IsType<RecordingSessionViewModel>(window.RecordingListBox.SelectedItem);
                _clock.Advance(300);
                await window.CheckSchedulesAsync();
                Assert.Equal(1, _lookups);
                Assert.False(window.HasActiveRecordings);
                Assert.True(session.SchedulePaused);
                Assert.Contains("재개 대기", session.ScheduleStatus);
                Assert.Equal(path, session.OutputFolder);
                Assert.Equal("720p 이하", session.QualityLabel);
                window.UpdateLayout();
                var text = Descendants<TextBlock>(window.SelectedDetailHost).Where(t => t.IsVisible)
                    .Select(t => t.Text).ToArray();
                Assert.Contains(path, text);
                Assert.Contains(Url, text);
                Assert.Contains("방송 시작 대기 · 최대 120분", text);
                Click(window, "예약 재개");
                await window.CheckSchedulesAsync();
                Assert.Equal(2, _lookups);
                Click(window, "예약 취소");
                Assert.Null(Assert.Single(Storage.Load("").Items).Schedule);
                _clock.Advance(300);
                await window.CheckSchedulesAsync();
                Assert.Equal(2, _lookups);
                Assert.Equal("녹화 시작", session.PrimaryActionLabel);
            }
            finally
            {
                dialog.Close();
                if (window.IsVisible) window.Close();
            }
        });

    [Fact]
    public Task ClosingOwnedWindowKeepsPendingScheduleUntilOwnerExits() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var owner = TestWindowHost.ShowHidden(new Window());
            var window = ShowWindow();
            window.Owner = owner;
            var dialog = TestWindowHost.ShowHidden(new AddRecordingDialog(Url, _folder.FullName));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                dialog.StartMode.SelectedIndex = 2;
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.True(window.AddSchedule(dialog));
                window.Close();
                Assert.Equal(WindowState.Minimized, window.WindowState);
                await window.CheckSchedulesAsync();
                Assert.Equal(1, _lookups);
                owner.Close();
                Assert.False(window.IsVisible);
                _clock.Advance(60);
                await window.CheckSchedulesAsync();
                Assert.Equal(1, _lookups);
                Assert.NotNull(Assert.Single(Storage.Load("").Items).Schedule);
            }
            finally
            {
                dialog.Close();
                if (owner.IsVisible) owner.Close();
                if (window.IsVisible) window.Close();
            }
        });

    [Fact]
    public Task TimedRecordingUsesSelectedFolderAndSendsStopAtEnd() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            CompileDownloader();
            var path = Directory.CreateDirectory(Path.Combine(_folder.FullName, "video")).FullName;
            File.WriteAllText(Path.Combine(path, "record"), "");
            var window = ShowWindow(live: true);
            var dialog = TestWindowHost.ShowHidden(new AddRecordingDialog(Url, path));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                dialog.StartMode.SelectedIndex = 1;
                dialog.UtcOffset.Text = "+09:00";
                dialog.StartTime.Text = "2026-12-26 00:01";
                dialog.EndTime.Text = "2026-12-26 00:02";
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.True(window.AddSchedule(dialog));
                await window.CheckSchedulesAsync();
                Assert.Equal(0, _lookups);
                _clock.Advance(60);
                await window.CheckSchedulesAsync();
                Assert.True(window.HasActiveRecordings);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                while (!File.Exists(Path.Combine(path, "started"))) await Task.Delay(10, timeout.Token);
                _clock.Advance(60);
                await window.CheckSchedulesAsync();
                while (window.HasActiveRecordings) await Task.Delay(10, timeout.Token);
                Assert.Equal("q", File.ReadAllText(Path.Combine(path, "stopped")));
                Assert.Equal(1, _lookups);
                Assert.Null(Assert.Single(Storage.Load("").Items).Schedule);
                var session = Assert.IsType<RecordingSessionViewModel>(window.RecordingListBox.SelectedItem);
                Assert.Contains("종료 시각", session.ScheduleStatus);
            }
            finally
            {
                dialog.Close();
                window.Close();
            }
        });

    [Fact]
    public Task LegacyCatalogStaysIdleAndPasswordIsAbsentFromNewFiles() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            File.WriteAllText(Storage.CatalogFilePath, """
                {"items":[{"id":"legacy","streamUrl":"https://play.sooplive.com/sample",
                    "requiresCredentials":true,"username":"subscriber","password":"never-on-disk-3288"}]}
                """);
            var window = ShowWindow();
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var session = Assert.IsType<RecordingSessionViewModel>(window.RecordingListBox.SelectedItem);
                Assert.Equal(RecordingSessionState.Idle, session.State);
                Assert.False(session.HasSchedule);
                Assert.Null(session.Request.Password);
                Assert.DoesNotContain(Secret, JsonSerializer.Serialize(session.Request with { Password = Secret }));
                await window.CheckSchedulesAsync();
                Assert.Equal(0, _lookups);
            }
            finally { window.Close(); }
            Assert.DoesNotContain(Secret, File.ReadAllText(Storage.CatalogFilePath));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ManualLoginIsOnlySentToTheRecorder(bool login) =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            CompileDownloader();
            Storage.Save(new(_folder.FullName, [new("auth", Url + "/99", "sample", "live", "best",
                null, true, "viewer", DateTimeOffset.Now)]));
            var metadataLogins = 0;
            var window = TestWindowHost.ShowHidden(new RecordingWindow(null, Storage, _folder.FullName,
                _ => true, Tools, (_, request, _) =>
                {
                    if (request.Username != null || request.Password != null) metadataLogins++;
                    return Task.FromResult(new SoopResolvedStreamMetadata("sample", "live", null));
                }));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var submit = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = Assert.Single(window.OwnedWindows.OfType<RecordingCredentialsDialog>());
                    try
                    {
                        dialog.PasswordBox.Password = Secret;
                        Descendants<Button>(dialog).Single(b => b.IsVisible &&
                            Equals(b.Content, login ? "녹화 시작" : "로그인 없이 녹화"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                Click(window, "인증 후 녹화");
                await submit;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (window.HasActiveRecordings) await Task.Delay(10, timeout.Token);
                var result = Assert.Single(new RecordingHistoryService(_folder.FullName).Items).Result!;
                Assert.Equal(login ? 1 : 3, result.ExitCode);
                Assert.Equal(login, Assert.Single(Storage.Load("").Items).RequiresCredentials);
                Assert.Equal(0, metadataLogins);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ExplorerChoiceInAddDialogDoesNotUseTypedCredentials() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var dialog = TestWindowHost.ShowHidden(new AddRecordingDialog(Url + "/99", _folder.FullName, true));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                dialog.SubscriberRecordingCheckBox.IsChecked = true;
                dialog.UsernameTextBox.Text = "old";
                dialog.PasswordBox.Password = Secret;
                dialog.ExplorerCheckBox.IsChecked = true;
                Assert.True(dialog.UseExplorer);
                Assert.False(dialog.DirectLogin.IsVisible);
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.Null(dialog.Username);
                Assert.Null(dialog.Password);
                Assert.Empty(dialog.PasswordBox.Password);
                dialog.StartMode.SelectedIndex = 2;
                Assert.False(dialog.UseExplorer);
            }
            finally { dialog.Close(); }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ExplorerLoginUsesOnlySelectedProfileAndRejectsWithoutFallback(bool scheduled) =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            CompileDownloader();
            var path = _folder.FullName;
            Storage.Save(new(path, [new RecordingCatalogItem("auth", scheduled ? Url : Url + "/99",
                "sample", "live", "best", null, true, "previous", DateTimeOffset.Now)
                { Schedule = scheduled ? new(null, null, 10, path) : null }]));
            RecordingRequest? sent = null;
            var window = TestWindowHost.ShowHidden(new RecordingWindow(null, Storage, path, _ => true, Tools,
                clock: _clock, lookup: (_, _) => Task.FromResult<string?>(Url + "/99"))
            {
                ExplorerStream = (request, _) =>
                {
                    sent = request;
                    throw new HttpRequestException(Secret, null, System.Net.HttpStatusCode.Forbidden);
                }
            });
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var submit = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = Assert.Single(window.OwnedWindows.OfType<RecordingCredentialsDialog>());
                    try
                    {
                        dialog.PasswordBox.Password = Secret;
                        Descendants<Button>(dialog).Single(b => b.IsVisible && Equals(b.Content, "왼쪽 탐색 프로필로 녹화"))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                Click(window, scheduled ? "인증 후 재개" : "인증 후 녹화");
                await submit;
                if (scheduled) await window.CheckSchedulesAsync();
                Assert.NotNull(sent);
                Assert.Equal(Url + "/99", sent.StreamUrl);
                Assert.Null(sent.Username);
                Assert.Null(sent.Password);
                var session = Assert.IsType<RecordingSessionViewModel>(window.RecordingListBox.SelectedItem);
                Assert.True(session.RequiresCredentials);
                Assert.Equal(scheduled, session.SchedulePaused);
                Assert.Contains("왼쪽 SOOP 탐색", session.Activities[0].Message);
                Assert.Equal(RecordingOutputStatus.AuthenticationRequired,
                    Assert.Single(new RecordingHistoryService(path).Items).Result!.OutputStatus);
                Assert.False(File.Exists(Path.Combine(path, "attempt")));
                foreach (var file in _folder.GetFiles("*.json"))
                    Assert.DoesNotContain(Secret, File.ReadAllText(file.FullName));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task ToolDisconnectThenAuthenticationErrorPausesWithoutMoreLaunches() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            CompileDownloader();
            var window = ShowWindow(live: true);
            var dialog = TestWindowHost.ShowHidden(new AddRecordingDialog(Url, _folder.FullName));
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                dialog.StartMode.SelectedIndex = 2;
                Assert.Null(dialog.ReadInput(_clock.GetUtcNow()));
                Assert.True(window.AddSchedule(dialog));
                var session = Assert.IsType<RecordingSessionViewModel>(window.RecordingListBox.SelectedItem);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                async Task RunAsync()
                {
                    await window.CheckSchedulesAsync();
                    while (window.HasActiveRecordings) await Task.Delay(10, timeout.Token);
                }
                await RunAsync();
                Assert.Contains("5초 후", session.ScheduleStatus);
                _clock.Advance(5);
                await RunAsync();
                Assert.True(session.SchedulePaused);
                Assert.Contains("인증 필요", session.ScheduleStatus);
                _clock.Advance(200);
                await RunAsync();
                Assert.Equal(2, _lookups);
                Assert.Equal(2, new RecordingHistoryService(_folder.FullName).Items.Count);
                var restored = Assert.Single(Storage.Load("").Items);
                Assert.True(restored.RequiresCredentials);
                Assert.NotNull(restored.Schedule);
                Click(window, "예약 취소");
                Assert.False(session.HasSchedule);

                using var manual = new RecordingSessionViewModel("auth", new(Url + "/99", _folder.FullName,
                    "best", DateTimeOffset.Now), requiresCredentials: true) { History = new(_folder.FullName) };
                var result = await manual.StartAsync(Tools.ManagedExecutablePath, Tools.ManagedFfmpegPath,
                    _folder.FullName, "subscriber", Secret);
                Assert.Equal(RecordingFailure.Authentication, result.Failure);
                foreach (var file in _folder.GetFiles("*.json"))
                    Assert.DoesNotContain(Secret, File.ReadAllText(file.FullName));
            }
            finally
            {
                dialog.Close();
                window.Close();
            }
        });

    private void CompileDownloader()
    {
        var source = Path.Combine(_folder.FullName, "test.cs");
        File.WriteAllText(source, """
            using System;
            using System.IO;
            class Downloader {
                static int Main(string[] args) {
                    if (!args[args.Length - 1].EndsWith("/99")) return 2;
                    if (File.Exists("record")) {
                        File.WriteAllText("started", "");
                        File.WriteAllText("stopped", Console.ReadLine());
                        return 0;
                    }
                    int password = Array.IndexOf(args, "--password");
                    if (password >= 0) Console.Error.WriteLine("ERROR: login failed " + args[password + 1]);
                    else if (Array.IndexOf(args, "--retries") < 0) return 3;
                    else if (File.Exists("attempt")) Console.Error.WriteLine("ERROR: HTTP Error 403: Forbidden");
                    else Console.Error.WriteLine("ERROR: connection reset by peer");
                    File.WriteAllText("attempt", "");
                    return 1;
                }
            }
            """);
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using var build = Process.Start(new ProcessStartInfo(compiler)
        {
            ArgumentList = { "/nologo", "/out:" + Tools.ManagedExecutablePath, source },
            CreateNoWindow = true
        })!;
        build.WaitForExit();
        Assert.Equal(0, build.ExitCode);
        File.WriteAllText(Tools.ManagedFfmpegPath, "");
    }

    public void Dispose() => _folder.Delete(true);
}
