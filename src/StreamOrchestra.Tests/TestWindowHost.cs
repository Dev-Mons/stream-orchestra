using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace StreamOrchestra.Tests;

internal static class TestWindowHost
{
    private const double OffscreenGapDip = 1000;
    private const double MinimumWindowSpanDip = 2000;
    private const int OffscreenGapPx = 1000;
    private const int MinimumWindowSpanPx = 2000;

    private const int WhCallWndProc = 4;
    private const int WhCbt = 5;
    private const int HcbtCreateWnd = 3;
    private const int HcbtDestroyWnd = 4;
    private const int HcbtActivate = 5;
    private const uint WmWindowPosChanging = 0x0046;
    private const uint WmNcDestroy = 0x0082;
    private const int SmXVirtualScreen = 76;
    private const int WsChild = 0x40000000;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExToolWindow = 0x00000080;
    private const int WsExAppWindow = 0x00040000;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const nuint SubclassId = 0x534F5457;

    private static readonly HookProc s_cbtHookProc = CbtHookCallback;
    private static readonly HookProc s_callWndHookProc = CallWndProcHookCallback;
    private static readonly SubclassProc s_subclassProc = WindowSubclassCallback;

    [ThreadStatic]
    private static nint s_cbtHook;

    [ThreadStatic]
    private static nint s_callWndHook;

    [ThreadStatic]
    private static HashSet<nint>? s_offscreenWindows;

    [ModuleInitializer]
    internal static void Initialize()
    {
        EventManager.RegisterClassHandler(
            typeof(Popup),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnPopupLoaded),
            handledEventsToo: true);
    }

    internal static T PrepareHidden<T>(T window) where T : Window
    {
        EnsureThreadHooks();
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.WindowState = WindowState.Normal;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Left = GetOffscreenLeftDip(window);
        window.Top = SystemParameters.WorkArea.Top;
        return window;
    }

    internal static T ShowHidden<T>(T window) where T : Window
    {
        PrepareHidden(window);
        window.Show();
        return window;
    }

    private static void OnPopupLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Popup { Child: UIElement child })
        {
            child.Opacity = 0;
        }
    }

    private static double GetOffscreenLeftDip(Window window)
    {
        var width = double.IsNaN(window.Width) || window.Width <= 0
            ? MinimumWindowSpanDip
            : Math.Max(window.Width, MinimumWindowSpanDip);
        return Math.Min(SystemParameters.VirtualScreenLeft, 0) - width - OffscreenGapDip;
    }

    private static int GetOffscreenLeftPx(int windowWidthPx)
    {
        var width = windowWidthPx <= 0
            ? MinimumWindowSpanPx
            : Math.Max(windowWidthPx, MinimumWindowSpanPx);
        return Math.Min(GetSystemMetrics(SmXVirtualScreen), 0) - width - OffscreenGapPx;
    }

    private static void EnsureThreadHooks()
    {
        var threadId = GetCurrentThreadId();
        if (s_cbtHook == 0)
        {
            s_cbtHook = SetWindowsHookEx(WhCbt, s_cbtHookProc, 0, threadId);
        }

        if (s_callWndHook == 0)
        {
            s_callWndHook = SetWindowsHookEx(WhCallWndProc, s_callWndHookProc, 0, threadId);
        }
    }

    private static nint CbtHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode == HcbtActivate)
        {
            return 1;
        }

        if (nCode == HcbtDestroyWnd)
        {
            s_offscreenWindows?.Remove(wParam);
        }
        else if (nCode == HcbtCreateWnd && lParam != 0)
        {
            var cbt = Marshal.PtrToStructure<CbtCreateWnd>(lParam);
            if (cbt.lpcs != 0)
            {
                var cs = Marshal.PtrToStructure<CreateStruct>(cbt.lpcs);
                if ((cs.style & WsChild) == 0)
                {
                    var isPopupWindow = (cs.style & WsPopup) != 0 && (cs.dwExStyle & WsExNoActivate) != 0;
                    if (!isPopupWindow)
                    {
                        (s_offscreenWindows ??= []).Add(wParam);
                        cs.x = GetOffscreenLeftPx(cs.cx);
                    }

                    cs.dwExStyle = (cs.dwExStyle & ~WsExAppWindow) | WsExNoActivate | WsExToolWindow;
                    Marshal.StructureToPtr(cs, cbt.lpcs, fDeleteOld: false);
                }
            }
        }

        return CallNextHookEx(s_cbtHook, nCode, wParam, lParam);
    }

    private static nint CallWndProcHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != 0 && s_offscreenWindows is { Count: > 0 } tracked)
        {
            var cwp = Marshal.PtrToStructure<CwpStruct>(lParam);
            if (cwp.message == WmWindowPosChanging && tracked.Contains(cwp.hwnd))
            {
                SetWindowSubclass(cwp.hwnd, s_subclassProc, SubclassId, 0);
            }
        }

        return CallNextHookEx(s_callWndHook, nCode, wParam, lParam);
    }

    private static nint WindowSubclassCallback(
        nint hWnd,
        uint uMsg,
        nint wParam,
        nint lParam,
        nuint uIdSubclass,
        nuint dwRefData)
    {
        if (uMsg == WmNcDestroy)
        {
            s_offscreenWindows?.Remove(hWnd);
            RemoveWindowSubclass(hWnd, s_subclassProc, SubclassId);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        var result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
        if (uMsg == WmWindowPosChanging && lParam != 0)
        {
            var wp = Marshal.PtrToStructure<WindowPos>(lParam);
            var virtualLeftPx = GetSystemMetrics(SmXVirtualScreen);
            var widthPx = (wp.flags & SwpNoSize) == 0 && wp.cx > 0
                ? wp.cx
                : GetWindowRect(hWnd, out var rect) ? Math.Max(rect.Right - rect.Left, 1) : MinimumWindowSpanPx;

            if ((wp.flags & SwpNoMove) == 0 && wp.x + widthPx > virtualLeftPx)
            {
                wp.x = GetOffscreenLeftPx(widthPx);
            }

            wp.flags |= SwpNoActivate;
            Marshal.StructureToPtr(wp, lParam, fDeleteOld: false);
        }

        return result;
    }

    private delegate nint HookProc(int nCode, nint wParam, nint lParam);

    private delegate nint SubclassProc(
        nint hWnd,
        uint uMsg,
        nint wParam,
        nint lParam,
        nuint uIdSubclass,
        nuint dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct CbtCreateWnd
    {
        public nint lpcs;
        public nint hwndInsertAfter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreateStruct
    {
        public nint lpCreateParams;
        public nint hInstance;
        public nint hMenu;
        public nint hwndParent;
        public int cy;
        public int cx;
        public int y;
        public int x;
        public int style;
        public nint lpszName;
        public nint lpszClass;
        public int dwExStyle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CwpStruct
    {
        public nint lParam;
        public nint wParam;
        public uint message;
        public nint hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectPx
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hWnd, out RectPx lpRect);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetCurrentThreadId();
}
