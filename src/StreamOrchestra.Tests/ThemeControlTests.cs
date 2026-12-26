using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using StreamOrchestra.App.Infrastructure;

namespace StreamOrchestra.Tests;

public sealed class ThemeControlTests
{
    [Fact]
    public Task ButtonsBadgesCardsAndFeedbackApplyToTheirTargets() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            Check<Button>("Button.Base", "Button.Default", "Button.Compact", "Button.Micro",
                "Button.Comfortable", "Button.Large", "Button.Primary", "Button.Secondary",
                "Button.Danger", "Button.Ghost", "Button.AccentTeal", "Button.Icon",
                "Button.Icon.Toolbar", "Button.Icon.Navigation", "Button.KeyCapture", "Button.OverlayRemove");
            Check<Border>("Badge.Count", "Badge.Status", "Badge.Live", "Badge.Success",
                "Badge.Warning", "Badge.Danger", "Badge.Neutral", "Badge.Info", "Chip.Filter");
            Check<Ellipse>("StatusDot");
            Check<Border>("Card.Surface", "Card.Selectable", "Card.Overlay", "Card.Media",
                "Card.BrandFallback", "Card.BrandEmpty", "Callout.Info", "Callout.Warning",
                "Callout.Danger", "Callout.Schedule", "Callout.Highlight");
            Check<ToolTip>("ToolTip.Dark");
            Check<ProgressBar>("ProgressBar.Storage");
            Check<Border>("Toast.Surface", "VolumeOverlay.Surface", "VolumeMiniOverlay.Surface");
            return Task.CompletedTask;
        });

    [Fact]
    public Task InputsSelectionListsAndSlidersHaveWorkingTemplates() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            Check<Control>("Input.Base");
            Check<TextBox>("TextBox.Default", "TextBox.Compact", "TextBox.Micro", "TextBox.Comfortable",
                "TextBox.Multiline", "TextBox.Search", "TextBox.Monospace");
            Check<PasswordBox>("PasswordBox.Default", "PasswordBox.Comfortable");
            Check<ComboBox>("ComboBox.Default", "ComboBox.Compact", "ComboBox.Comfortable");
            Check<ComboBoxItem>("ComboBoxItem.Dark");
            Check<ToggleButton>("Selection.ToggleBase");
            Check<CheckBox>("CheckBox.Default", "CheckBox.Compact");
            Check<RadioButton>("RadioButton.Default", "RadioButton.Compact");
            Check<ListBox>("ListBox.Surface");
            Check<ListBoxItem>("ListBoxItem.Default", "ListBoxItem.SelectableCard",
                "ListBoxItem.CompactRow", "ListBoxItem.TabChip");
            Check<Slider>("Slider.Default", "Slider.CompactVolume");
            Check<RepeatButton>("Slider.TrackButton");
            Check<Thumb>("Slider.Thumb");
            return Task.CompletedTask;
        });

    [Fact]
    public Task MenusScrollBarsDialogAndChromeApplyToTheirTargets() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            Check<Menu>("Menu.TopBar");
            Check<MenuItem>("MenuItem.TopLevel", "MenuItem.Submenu", "MenuItem.SubmenuBase");
            Check<ContextMenu>("ContextMenu.Dark");
            Check<Separator>("Separator.Menu");
            Check<Border>("Menu.PopupBorder");
            Check<ScrollBar>("ScrollBar.Vertical", "ScrollBar.Horizontal", "ScrollBar.Dark");
            Check<Thumb>("Thumb.ScrollBar");
            Check<RepeatButton>("RepeatButton.ScrollBar");
            Check<ScrollViewer>("ScrollViewer.Dark");
            Check<Border>("Dialog.HeaderBorder", "Dialog.FooterBorder", "Dialog.EmptyStateContainer");
            Check<TextBlock>("Dialog.TitleText", "Dialog.SubtitleText", "Dialog.FieldLabel",
                "Dialog.SectionTitle", "Dialog.HelperText", "Dialog.StatusText");
            Check<Button>("Button.Caption", "Button.Caption.Close", "Button.Caption.Fluent");
            return Task.CompletedTask;
        });

    private static void Check<T>(params string[] keys) where T : FrameworkElement, new()
    {
        foreach (var key in keys)
        {
            if (Styled<T>(key) is not Control control)
                continue;

            object Part(string name) => control.Template.FindName(name, control);
            switch (control)
            {
                case TextBox or PasswordBox:
                    Assert.IsType<ScrollViewer>(Part("PART_ContentHost"));
                    break;
                case ComboBox:
                    Assert.IsType<Popup>(Part("PART_Popup"));
                    break;
                case Slider or ScrollBar:
                    var track = Assert.IsType<Track>(Part("PART_Track"));
                    Assert.NotNull(track.Thumb);
                    break;
            }
        }
    }

    private static T Styled<T>(string key) where T : FrameworkElement, new()
    {
        var element = new T();
        element.Resources.MergedDictionaries.Add(new SharedThemeDictionary());
        var style = Assert.IsType<Style>(element.FindResource(key));
        Assert.Equal(typeof(T), style.TargetType);
        element.Style = style;
        var applied = element.ApplyTemplate();
        // Border, Ellipse and TextBlock use setters directly and have no ControlTemplate.
        switch (element)
        {
            case Control control:
                Assert.True(applied, key);
                Assert.NotNull(control.Template);
                break;
            case Border border:
                Assert.IsType<SolidColorBrush>(border.Background);
                break;
            case Ellipse dot:
                Assert.Same(dot.FindResource("Brush.Status.Neutral"), dot.Fill);
                break;
            case TextBlock text:
                Assert.IsType<SolidColorBrush>(text.Foreground);
                break;
        }
        Assert.True(style.IsSealed, key);
        element.Measure(new Size(480, 240));
        return element;
    }

    [Fact]
    public Task DisabledButtonOverridesLocalBackgroundOnRenderedBorder() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var button = Styled<Button>("Button.Base");
            var border = Assert.IsType<Border>(button.Template.FindName("Bd", button));
            button.Background = Brushes.Red;
            Assert.Same(Brushes.Red, border.Background);
            button.IsEnabled = false;
            Assert.Equal("#FF151518", Assert.IsType<SolidColorBrush>(border.Background).Color.ToString());
            button.IsEnabled = true;
            Assert.Same(Brushes.Red, border.Background);
            return Task.CompletedTask;
        });

    [Fact]
    public Task PopupAndContextMenuContentsResolveTheThemeWithoutAnApplication() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            Assert.Null(Application.Current);
            var menuItem = Styled<MenuItem>("MenuItem.TopLevel");
            var popup = Assert.IsType<Popup>(menuItem.Template.FindName("PART_Popup", menuItem));
            CheckPopupBorder(Assert.IsType<Border>(popup.Child), menuItem);

            var menu = Styled<ContextMenu>("ContextMenu.Dark");
            CheckPopupBorder(Assert.IsType<Border>(VisualTreeHelper.GetChild(menu, 0)), menu);
            var child = new MenuItem { Header = "Open" };
            menu.Items.Add(child);
            menu.Measure(new Size(320, 240));
            Assert.Same(menu.FindResource("MenuItem.Submenu"), child.Style.BasedOn);
            Assert.Same(menu.FindResource("Brush.Text.Primary"), child.Foreground);

            var explorer = new StreamOrchestra.App.Views.ExplorerPanel(
                new StreamOrchestra.App.Services.WebViewProfileService(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "so-theme-ctx-" + Guid.NewGuid().ToString("N")[..8])),
                new StreamOrchestra.App.Services.StreamNavigationService());
            var dragBorder = Assert.IsType<Border>(explorer.FindName("ExplorerDragSource"));
            var explorerMenu = Assert.IsType<ContextMenu>(dragBorder.ContextMenu);
            Assert.True(explorerMenu.ApplyTemplate());
            CheckPopupBorder(Assert.IsType<Border>(VisualTreeHelper.GetChild(explorerMenu, 0)), explorerMenu);
            return Task.CompletedTask;
        });

    [Fact]
    public Task InternalScrollViewersUseDarkScrollViewerStyle() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var listBox = Styled<ListBox>("ListBox.Surface");
            var listScroll = Assert.IsType<ScrollViewer>(listBox.Template.FindName("PART_ScrollViewer", listBox));
            Assert.Same(listBox.FindResource("ScrollViewer.Dark"), listScroll.Style);

            var comboBox = Styled<ComboBox>("ComboBox.Default");
            var popup = Assert.IsType<Popup>(comboBox.Template.FindName("PART_Popup", comboBox));
            var popupBorder = Assert.IsType<Border>(popup.Child);
            var comboScroll = Assert.IsType<ScrollViewer>(popupBorder.Child);
            Assert.Same(comboBox.FindResource("ScrollViewer.Dark"), comboScroll.Style);

            var textBox = Styled<TextBox>("TextBox.Default");
            var textScroll = Assert.IsType<ScrollViewer>(textBox.Template.FindName("PART_ContentHost", textBox));
            Assert.Same(textBox.FindResource("ScrollViewer.Dark"), textScroll.Style);

            Assert.NotEqual(
                Assert.IsType<SolidColorBrush>(listBox.FindResource("Brush.Surface.Card")).Color,
                Assert.IsType<SolidColorBrush>(listBox.FindResource("Brush.Surface.RowAlt")).Color);
            return Task.CompletedTask;
        });

    private static void CheckPopupBorder(Border border, FrameworkElement owner)
    {
        Assert.Same(owner.FindResource("Brush.Surface.Panel"), border.Background);
        var scroll = Assert.IsType<ScrollViewer>(border.Child);
        Assert.Same(owner.FindResource("ScrollViewer.Dark"), scroll.Style);
        Assert.Same(owner.FindResource("Brush.Text.Primary"), scroll.FindResource("Brush.Text.Primary"));
    }

    [Fact]
    public Task DarkTitleBarCanAttachAndDetachBeforeAndAfterHandleCreation() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var window = TestWindowHost.PrepareHidden(new Window());
            try
            {
                SetDarkMode(true);
                SetDarkMode(false);
                SetDarkMode(true);
                Assert.NotEqual(IntPtr.Zero, new WindowInteropHelper(window).EnsureHandle());
                SetDarkMode(false);
                SetDarkMode(true);
                SetDarkMode(false);
                Assert.False(window.IsVisible);
            }
            finally
            {
                window.Close();
            }
            return Task.CompletedTask;

            void SetDarkMode(bool enabled)
            {
                WindowChromeBehavior.SetEnableDarkTitleBar(window, enabled);
                Assert.Equal(enabled, WindowChromeBehavior.GetEnableDarkTitleBar(window));
            }
        });
}
