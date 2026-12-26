using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace StreamOrchestra.App.Views;

internal partial class DarkMessageDialog : Window
{
    internal MessageBoxResult Result { get; private set; }

    internal static MessageBoxResult Show(Window? owner, string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var dialog = new DarkMessageDialog(owner, message, title, buttons, image, defaultResult);
        dialog.ShowDialog();
        return dialog.Result;
    }

    internal DarkMessageDialog(Window? owner, string message, string title,
        MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
    {
        InitializeComponent();
        if (owner is not null && owner.CheckAccess() && owner.IsLoaded && owner.IsVisible &&
            PresentationSource.FromVisual(owner) is not null)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
        }

        Title = title;
        MessageText.Text = message;
        var (glyph, brush) = image switch
        {
            MessageBoxImage.Error => ("\uEA39", "Brush.Text.Danger"),
            MessageBoxImage.Warning => ("\uE7BA", "Brush.Text.Warning"),
            MessageBoxImage.Question => ("\uE9CE", "Brush.Text.Info"),
            _ => ("\uE946", "Brush.Text.Info")
        };
        Symbol.Text = glyph;
        Symbol.SetResourceReference(ForegroundProperty, brush);

        // X, Alt+F4 and closing the owner must be as safe as Escape.
        Result = buttons switch
        {
            MessageBoxButton.OK => MessageBoxResult.OK,
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            _ => throw new ArgumentOutOfRangeException(nameof(buttons))
        };
        if (defaultResult == MessageBoxResult.None)
            defaultResult = buttons == MessageBoxButton.OK ? MessageBoxResult.OK : MessageBoxResult.Yes;

        if (buttons == MessageBoxButton.OK)
        {
            AddAction("확인", MessageBoxResult.OK);
        }
        else
        {
            AddAction("예", MessageBoxResult.Yes);
            AddAction("아니요", MessageBoxResult.No);
            if (buttons == MessageBoxButton.YesNoCancel)
                AddAction("취소", MessageBoxResult.Cancel);
        }

        void AddAction(string label, MessageBoxResult choice)
        {
            var button = new Button
            {
                Content = label,
                MinWidth = 80,
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = choice == defaultResult,
                IsCancel = choice == Result,
                Style = (Style)FindResource(choice == defaultResult ? "Button.Primary" : "Button.Default")
            };
            button.Click += (_, _) =>
            {
                Result = choice;
                Close();
            };
            Actions.Children.Add(button);
            if (button.IsDefault)
                FocusManager.SetFocusedElement(this, button);
        }
    }
}
