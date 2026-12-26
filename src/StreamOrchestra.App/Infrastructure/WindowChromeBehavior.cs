using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace StreamOrchestra.App.Infrastructure;

public static class WindowChromeBehavior
{
    private const int ImmersiveDarkMode = 20;
    private const int LegacyImmersiveDarkMode = 19;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int CarbonBorderColorRef = 0x00292626;  // #262629 in 0x00BBGGRR
    private const int CarbonCaptionColorRef = 0x00161414; // #141416 in 0x00BBGGRR
    private const int CarbonTextColorRef = 0x00F5F4F4;    // #F4F4F5 in 0x00BBGGRR
    private const int DefaultColorRef = unchecked((int)0xFFFFFFFF);

    public static readonly DependencyProperty EnableDarkTitleBarProperty =
        DependencyProperty.RegisterAttached(
            "EnableDarkTitleBar", typeof(bool), typeof(WindowChromeBehavior),
            new PropertyMetadata(false, OnEnableDarkTitleBarChanged));

    public static bool GetEnableDarkTitleBar(DependencyObject target) =>
        (bool)target.GetValue(EnableDarkTitleBarProperty);

    public static void SetEnableDarkTitleBar(DependencyObject target, bool value) =>
        target.SetValue(EnableDarkTitleBarProperty, value);

    private static void OnEnableDarkTitleBarChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not Window window || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return;
        }

        StopWaiting(window);
        var enabled = (bool)e.NewValue;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            ApplyDarkMode(handle, enabled);
        }
        else if (enabled)
        {
            window.SourceInitialized += OnSourceInitialized;
            window.Closed += OnClosed;
        }
    }

    private static void OnSourceInitialized(object? sender, EventArgs e)
    {
        var window = (Window)sender!;
        StopWaiting(window);
        ApplyDarkMode(new WindowInteropHelper(window).Handle, GetEnableDarkTitleBar(window));
    }

    private static void OnClosed(object? sender, EventArgs e) => StopWaiting((Window)sender!);

    private static void StopWaiting(Window window)
    {
        window.SourceInitialized -= OnSourceInitialized;
        window.Closed -= OnClosed;
    }

    // Only change the DWM attribute. WindowChrome owns hit testing and frame geometry.
    private static void ApplyDarkMode(IntPtr handle, bool enabled)
    {
        var value = enabled ? 1 : 0;
        try
        {
            if (DwmSetWindowAttribute(handle, ImmersiveDarkMode, ref value, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(handle, LegacyImmersiveDarkMode, ref value, sizeof(int));
            }

            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var border = enabled ? CarbonBorderColorRef : DefaultColorRef;
                var caption = enabled ? CarbonCaptionColorRef : DefaultColorRef;
                var text = enabled ? CarbonTextColorRef : DefaultColorRef;
                _ = DwmSetWindowAttribute(handle, DwmwaBorderColor, ref border, sizeof(int));
                _ = DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref caption, sizeof(int));
                _ = DwmSetWindowAttribute(handle, DwmwaTextColor, ref text, sizeof(int));
            }
        }
        catch (DllNotFoundException)
        {
            // Leave the native frame unchanged when DWM is unavailable.
        }
        catch (EntryPointNotFoundException)
        {
            // The installed DWM library does not expose this attribute API.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
