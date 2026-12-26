using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StreamOrchestra.App.Infrastructure;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

public sealed class DarkMessageDialogTests
{
    [Theory]
    [InlineData(MessageBoxButton.OK, MessageBoxResult.None, "확인", MessageBoxResult.OK, MessageBoxResult.OK)]
    [InlineData(MessageBoxButton.YesNo, MessageBoxResult.None, "예|아니요", MessageBoxResult.Yes, MessageBoxResult.No)]
    [InlineData(MessageBoxButton.YesNo, MessageBoxResult.No, "예|아니요", MessageBoxResult.No, MessageBoxResult.No)]
    [InlineData(MessageBoxButton.YesNoCancel, MessageBoxResult.None, "예|아니요|취소", MessageBoxResult.Yes, MessageBoxResult.Cancel)]
    public Task ModalButtonsEnterEscapeAndCloseReturnTheExpectedChoice(MessageBoxButton buttons,
        MessageBoxResult selection, string labels, MessageBoxResult enter, MessageBoxResult dismiss) =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            async Task CheckAsync(Action<DarkMessageDialog> act, MessageBoxResult expected)
            {
                var dialog = new DarkMessageDialog(null, "본문", "제목", buttons, MessageBoxImage.Question, selection);
                var actions = dialog.Actions.Children.Cast<Button>().ToArray();
                Assert.Equal(labels, string.Join("|", actions.Select(b => b.Content)));
                var primary = Assert.Single(actions, b => b.IsDefault);
                Assert.Same(primary, FocusManager.GetFocusedElement(dialog));
                Assert.Same(dialog.FindResource("Button.Primary"), primary.Style);
                Assert.Single(actions, b => b.IsCancel);

                TestWindowHost.PrepareHidden(dialog);
                var operation = dialog.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        act(dialog);
                        Assert.False(dialog.IsVisible);
                    }
                    finally
                    {
                        if (dialog.IsVisible) dialog.Close();
                    }
                }, DispatcherPriority.ApplicationIdle);
                dialog.ShowDialog();
                await operation;
                Assert.Equal(expected, dialog.Result);
            }

            await CheckAsync(d => AccessKeyManager.ProcessKey(PresentationSource.FromVisual(d), "\r", false), enter);
            await CheckAsync(d => AccessKeyManager.ProcessKey(PresentationSource.FromVisual(d), "\x1b", false), dismiss);
            await CheckAsync(d => d.Close(), dismiss);
            foreach (var label in labels.Split('|'))
            {
                var choice = label switch
                {
                    "확인" => MessageBoxResult.OK,
                    "예" => MessageBoxResult.Yes,
                    "아니요" => MessageBoxResult.No,
                    _ => MessageBoxResult.Cancel
                };
                await CheckAsync(d => d.Actions.Children.Cast<Button>().Single(b => Equals(b.Content, label))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), choice);
            }
        });

    [Fact]
    public Task OnlyVisibleOwnersAreAttached() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            static void Check(Window? owner, bool attach)
            {
                var dialog = new DarkMessageDialog(owner, "본문", "제목", MessageBoxButton.OK,
                    MessageBoxImage.Information, MessageBoxResult.None);
                Assert.Same(attach ? owner : null, dialog.Owner);
                Assert.Equal(attach ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                    dialog.WindowStartupLocation);
                Assert.Equal(!attach, dialog.ShowInTaskbar);
                dialog.Close();
            }

            Check(null, false);
            var owner = new Window();
            try
            {
                Check(owner, false);
                TestWindowHost.ShowHidden(owner);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(owner, true);
                owner.Hide();
                Check(owner, false);
            }
            finally
            {
                owner.Close();
            }
            Check(owner, false);
        });

    [Fact]
    public Task LongMessagesWrapAndScrollWithoutMovingActions() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            CheckLayout(1.25);
            CheckLayout(1.5);
            return Task.CompletedTask;
        });

    private static void CheckLayout(double scale)
    {
        var message = new string('a', 500) + "\n\n" + string.Join("\n", Enumerable.Repeat("변경 내역", 60));
        var dialog = new DarkMessageDialog(null, message, "업데이트", MessageBoxButton.YesNoCancel,
            MessageBoxImage.Information, MessageBoxResult.None);
        try
        {
            var root = (FrameworkElement)dialog.Content;
            // Materialize the ScrollViewer template before setting DPI on its visual tree.
            root.Measure(new Size(dialog.Width - 16, double.PositiveInfinity));
            VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
            root.Measure(new Size(dialog.Width - 16, double.PositiveInfinity));
            root.Arrange(new Rect(root.DesiredSize));
            root.UpdateLayout();
            Assert.True(WindowChromeBehavior.GetEnableDarkTitleBar(dialog));
            Assert.Same(dialog.FindResource("Brush.Surface.Dialog"), dialog.Background);
            Assert.Equal(scale, VisualTreeHelper.GetDpi(dialog.MessageText).DpiScaleX);
            Assert.Equal(message, dialog.MessageText.Text);
            Assert.Equal(TextWrapping.Wrap, dialog.MessageText.TextWrapping);
            var scroll = dialog.MessageScroll;
            Assert.Equal(0, scroll.ScrollableWidth);
            Assert.True(scroll.ScrollableHeight > 0);
            var start = dialog.Actions.TranslatePoint(new Point(), root);
            Assert.True(start.Y >= scroll.TranslatePoint(new Point(0, scroll.ActualHeight), root).Y);
            Assert.True(start.Y + dialog.Actions.ActualHeight <= root.ActualHeight);
            Assert.True(start.X >= 0 && start.X + dialog.Actions.ActualWidth <= root.ActualWidth);
            scroll.ScrollToEnd();
            root.UpdateLayout();
            Assert.Equal(scroll.ScrollableHeight, scroll.VerticalOffset, 3);
            Assert.Equal(start, dialog.Actions.TranslatePoint(new Point(), root));
        }
        finally
        {
            dialog.Close();
        }
    }
}
