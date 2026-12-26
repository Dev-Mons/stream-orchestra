using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

[Collection(nameof(WindowChromeCollection))]
public sealed class RecordingWindowLayoutTests
{
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    [Fact]
    public Task MinimumWidthKeepsTitleAndDetailValuesVisible() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var folder = Directory.CreateTempSubdirectory();
            var window = new App.Views.RecordingWindow(null, new RecordingCatalogStorageService(folder.FullName),
                folder.FullName, null, new RecordingToolService(toolsFolder: folder.FullName))
                { ShowInTaskbar = false, Opacity = 0, Width = 1020, MinHeight = 680, Height = 680 };
            try
            {
                TestWindowHost.ShowHidden(window);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var request = new RecordingRequest("https://play.sooplive.com/test", folder.FullName, "best", DateTimeOffset.Now);
                var session = new RecordingSessionViewModel("job", request, displayName: "채널 A");
                window.Track(session, Task.FromResult(new RecordingResult(RecordingCompletion.Completed, 0, "ok")));
                window.RecordingListBox.SelectedItem = session;
                window.UpdateLayout();
                var title = Descendants<TextBlock>(window.RecordingListBox).Single(t => t.Text == session.DisplayName);
                Assert.Equal(Color.FromRgb(0xF4, 0xF4, 0xF5), Assert.IsType<SolidColorBrush>(title.Foreground).Color);
                var host = window.SelectedDetailHost;
                var viewport = Descendants<ScrollContentPresenter>(host).First();
                foreach (var value in new[] { session.StateLabel, session.ElapsedText, session.FileSizeText })
                {
                    var block = Descendants<TextBlock>(host).Single(t => t.Text == value);
                    var right = block.TranslatePoint(new Point(block.ActualWidth, 0), viewport).X;
                    Assert.InRange(right, 1, viewport.ActualWidth + 1);
                    var natural = new TextBlock
                    {
                        Text = value, FontFamily = block.FontFamily, FontSize = block.FontSize, FontWeight = block.FontWeight
                    };
                    natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Assert.True(block.ActualWidth >= natural.DesiredSize.Width - 1,
                        $"{value}: {block.ActualWidth} / {natural.DesiredSize.Width}");
                }
            }
            finally
            {
                window.Close();
                folder.Delete(true);
            }
        });

    [Fact]
    public Task SuccessfulRecheckClearsHistorySaveWarning() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var folder = Directory.CreateTempSubdirectory();
            var request = new RecordingRequest("https://play.sooplive.com/test", folder.FullName, "best", DateTimeOffset.Now);
            using var session = new RecordingSessionViewModel("job", request);
            new RecordingHistoryService(folder.FullName).Begin(session);
            App.Views.RecordingWindow window;
            using (File.Open(Path.Combine(folder.FullName, "recording-history.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                window = new App.Views.RecordingWindow(null, new RecordingCatalogStorageService(folder.FullName),
                    folder.FullName, null, new RecordingToolService(toolsFolder: folder.FullName))
                    { ShowInTaskbar = false, Opacity = 0 };
            }
            try
            {
                TestWindowHost.ShowHidden(window);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.Equal(Visibility.Visible, window.HistoryWarning.Visibility);
                window.HistoryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                var recheck = Descendants<Button>(window.HistoryList).Single(b => Equals(b.Content, "파일 재검사"));
                recheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Collapsed, window.HistoryWarning.Visibility);
            }
            finally
            {
                window.Close();
                folder.Delete(true);
            }
        });

    [Fact]
    public void RecordingWorkspace_ProvidesQueueSelectionAndFriendlyDetailView()
    {
        var document = LoadDocument("RecordingWindow.xaml");

        var recordingList = FindByName(document, "RecordingListBox");
        Assert.Equal("RecordingListBox_SelectionChanged", Attribute(recordingList, "SelectionChanged"));
        Assert.NotNull(FindByName(document, "RecordingSearchTextBox"));
        Assert.NotNull(FindByName(document, "SelectedDetailHost"));
        Assert.NotNull(FindByName(document, "EmptyDetailPanel"));
        Assert.Equal("방송 추가", Attribute(FindByName(document, "AddRecordingButton"), "Content"));
        var openOutputFolderButton = FindByName(document, "OpenOutputFolderButton");
        Assert.Equal("폴더 열기", Attribute(openOutputFolderButton, "Content"));
        Assert.Equal("OpenSelectedFolderButton_Click", Attribute(openOutputFolderButton, "Click"));
        Assert.Contains(document.Descendants(), element =>
            element.Name.LocalName == "TextBlock" && Attribute(element, "Text") == "최근 활동");
        Assert.Contains(document.Descendants(), element =>
            element.Name.LocalName == "Button" && Attribute(element, "Content") == "{Binding PrimaryActionLabel}");
        Assert.Contains(document.Descendants(), element =>
            element.Name.LocalName == "Button" && Attribute(element, "Content") == "방송 제거");
        Assert.Contains(document.Descendants(), element =>
            element.Name.LocalName == "Button" && Attribute(element, "Content") == "저장 위치 변경");
    }

    [Fact]
    public void RecordingWorkspace_SelectionRemainsInteractiveAndUpdatesDetailContent()
    {
        var document = LoadDocument("RecordingWindow.xaml");
        var codeBehind = File.ReadAllText(GetViewPath("RecordingWindow.xaml.cs"));
        var listItemStyle = document.Descendants().Single(element =>
            element.Name.LocalName == "Style" && Attribute(element, "Key") == "RecordingListItemStyle");

        Assert.DoesNotContain(listItemStyle.Descendants(), element =>
            element.Name.LocalName == "Setter" &&
            Attribute(element, "Property") == "Focusable" &&
            Attribute(element, "Value") == "False");
        Assert.Contains(
            "SelectedDetailHost.Content = RecordingListBox.SelectedItem;",
            codeBehind);
    }

    [Fact]
    public void RecordingWorkspace_RemovesDeveloperConsoleAndCredentialFormFromMainScreen()
    {
        var document = LoadDocument("RecordingWindow.xaml");

        Assert.Null(FindByNameOrDefault(document, "LogTextBox"));
        Assert.Null(FindByNameOrDefault(document, "UsernameTextBox"));
        Assert.Null(FindByNameOrDefault(document, "PasswordBox"));
        Assert.Null(FindByNameOrDefault(document, "StreamUrlTextBox"));
        Assert.DoesNotContain(document.Descendants(), element =>
            element.Name.LocalName == "TextBlock" && Attribute(element, "FontFamily") == "Consolas");
    }

    [Fact]
    public void AddRecordingDialog_KeepsAdvancedInputsInGuidedFlow()
    {
        var document = LoadDocument("AddRecordingDialog.xaml");

        Assert.NotNull(FindByName(document, "StreamUrlTextBox"));
        Assert.Null(FindByNameOrDefault(document, "OutputFolderTextBox"));
        Assert.NotNull(FindByName(document, "QualityComboBox"));
        Assert.NotNull(FindByName(document, "SubscriberRecordingCheckBox"));
        Assert.NotNull(FindByName(document, "CredentialsPanel"));
        Assert.Equal("Collapsed", Attribute(FindByName(document, "CredentialsPanel"), "Visibility"));
    }

    [Fact]
    public void CodeBehind_UsesIndependentSessionPerRecordingAndFiveSlotLimit()
    {
        var codeBehind = File.ReadAllText(GetViewPath("RecordingWindow.xaml.cs"));
        var sessionCode = File.ReadAllText(GetModelPath("RecordingSessionViewModel.cs"));

        Assert.Contains("MaxConcurrentRecordings = 5", codeBehind);
        Assert.Contains("ObservableCollection<RecordingSessionViewModel>", codeBehind);
        Assert.Contains("new RecordingSessionViewModel(", codeBehind);
        Assert.Contains("_recordingService = new SoopRecordingService();", sessionCode);
        Assert.Contains("recording.RequestStop()", codeBehind);
        Assert.Contains("Task.WhenAll(_recordingTasks.Values.ToArray())", codeBehind);
        Assert.Contains("RecordingCatalogStorageService", codeBehind);
        Assert.Contains("SoopStreamMetadataService", codeBehind);
        Assert.Contains("SaveCatalog()", codeBehind);
    }

    private static XDocument LoadDocument(string fileName) => XDocument.Load(GetViewPath(fileName));

    private static string GetViewPath(string fileName) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory,
        "..",
        "..",
        "..",
        "..",
        "StreamOrchestra.App",
        "Views",
        fileName));

    private static string GetModelPath(string fileName) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory,
        "..",
        "..",
        "..",
        "..",
        "StreamOrchestra.App",
        "Models",
        fileName));

    private static XElement FindByName(XDocument document, string name) =>
        document.Descendants().Single(element => Attribute(element, "Name") == name);

    private static XElement? FindByNameOrDefault(XDocument document, string name) =>
        document.Descendants().SingleOrDefault(element => Attribute(element, "Name") == name);

    private static string? Attribute(XElement element, string name) =>
        element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == name)?.Value;
}
