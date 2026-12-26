using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

public sealed class RecordingCredentialsDialogTests
{
    [Fact]
    public Task MissingPasswordShowsOwnedAlertAndLeavesCredentialsOpen() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var credentials = new RecordingCredentialsDialog("test");
            try
            {
                TestWindowHost.ShowHidden(credentials);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var root = (Grid)credentials.Content;
                var footerBorder = root.Children.OfType<Border>().Single(border => Grid.GetRow(border) == 2);
                var footer = (StackPanel)footerBorder.Child;
                var start = footer.Children.OfType<Button>().Single(b => Equals(b.Content, "녹화 시작"));
                var inspect = credentials.Dispatcher.InvokeAsync(() =>
                {
                    var alert = Assert.Single(credentials.OwnedWindows.OfType<DarkMessageDialog>());
                    try
                    {
                        Assert.Equal("계정 확인", alert.Title);
                        Assert.Contains("비밀번호", alert.MessageText.Text);
                        Assert.Equal(MessageBoxResult.OK, alert.Result);
                    }
                    finally { alert.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await inspect;
                Assert.True(credentials.IsVisible);
                Assert.Empty(credentials.Password);
            }
            finally { credentials.Close(); }
        });
}
