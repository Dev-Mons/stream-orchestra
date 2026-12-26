using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace StreamOrchestra.Tests;

public sealed class TestWindowHostTests
{
    private const int SmXVirtualScreen = 76;

    [Fact]
    public Task ShowHidden_KeepsWindowAndCenterOwnerDialogOffscreenWithoutStealingFocus() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var virtualLeftPx = GetSystemMetrics(SmXVirtualScreen);
            var owner = new Window { Width = 640, Height = 420 };
            try
            {
                TestWindowHost.ShowHidden(owner);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                var ownerHandle = new WindowInteropHelper(owner).Handle;
                Assert.NotEqual(0, ownerHandle);
                Assert.False(owner.ShowInTaskbar);
                Assert.False(owner.ShowActivated);
                Assert.True(GetWindowRect(ownerHandle, out var ownerRect));
                Assert.True(ownerRect.Right <= virtualLeftPx,
                    $"Owner window was on-screen: Right={ownerRect.Right}, VirtualLeft={virtualLeftPx}");
                Assert.NotEqual(ownerHandle, GetForegroundWindow());

                var dialog = new Window
                {
                    Owner = owner,
                    Width = 480,
                    Height = 320,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };

                RectPx dialogRect = default;
                nint dialogHandle = 0;
                nint dialogForeground = 0;
                var inspect = owner.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        dialogHandle = new WindowInteropHelper(dialog).Handle;
                        Assert.True(GetWindowRect(dialogHandle, out dialogRect));
                        dialogForeground = GetForegroundWindow();
                    }
                    finally
                    {
                        dialog.Close();
                    }
                }, DispatcherPriority.ApplicationIdle);

                dialog.ShowDialog();
                await inspect.Task;

                Assert.NotEqual(0, dialogHandle);
                Assert.True(dialogRect.Right <= virtualLeftPx,
                    $"Modal dialog was on-screen: Left={dialogRect.Left}, Right={dialogRect.Right}, VirtualLeft={virtualLeftPx}");
                Assert.NotEqual(dialogHandle, dialogForeground);
            }
            finally
            {
                owner.Close();
            }
        });

    [StructLayout(LayoutKind.Sequential)]
    private struct RectPx
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RectPx lpRect);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
