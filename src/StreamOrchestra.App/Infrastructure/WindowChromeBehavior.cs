using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace StreamOrchestra.App.Infrastructure;

public static class WindowChromeBehavior
{
    private const int ImmersiveDarkMode = 20;
    private const int LegacyImmersiveDarkMode = 19;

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
