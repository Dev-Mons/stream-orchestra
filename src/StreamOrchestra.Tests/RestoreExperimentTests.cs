using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class RestoreExperimentTests
{
    [Fact]
    public async Task DelayedWebViewRestore()
    {
        var path = Environment.GetEnvironmentVariable("STREAM_RESTORE_CSV");
        var experiment = !string.IsNullOrWhiteSpace(path);
        if (experiment) File.WriteAllText(path!, "count,limit,repeat,restart,first,total,failed,peak,cpuMs,workingMiB,navigations\n");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var lifetime = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            try
            {
                while (true) _ = Respond(await listener.AcceptTcpClientAsync(lifetime.Token));
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            foreach (var n in experiment ? new[] { 16, 9, 4 } : new[] { 4 })
            foreach (var repeat in experiment ? new[] { 1, 2 } : new[] { 1 })
            foreach (var limit in !experiment ? new[] { 4 } : repeat == 1 ? new[] { 1, 4 } : new[] { 4, 1 })
            {
                var dir = Directory.CreateTempSubdirectory();
                try
                {
                    foreach (var restart in experiment ? new[] { 0, 1 } : new[] { 0 })
                    {
                        await OnDispatcher(async () =>
                        {
                            var result = await Measure(n, limit, dir.FullName, $"http://{listener.LocalEndpoint}");
                            if (experiment) File.AppendAllText(path!, $"{n},{limit},{repeat},{restart},{result}\n");
                        });
                        await Task.Delay(700);
                    }
                }
                finally
                {
                    DesktopCleanup.Delete(dir);
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            await server;
        }
    }

    // Silent 10 s, 5 fps VP8 fixture. A white square blinks on a blue background.
    private static readonly string Video = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "restore-video.webm")));

    internal static async Task Respond(TcpClient client, bool failFirst = false)
    {
        using (client)
        try
        {
            using var reader = new StreamReader(client.GetStream());
            var request = await reader.ReadLineAsync();
            if (request is null || (failFirst && request.StartsWith("GET /1 ", StringComparison.Ordinal))) return;
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            await Task.Delay(80);
            var page = $"""
                <!doctype html><video autoplay muted loop playsinline src="data:video/webm;base64,{Video}"></video>
                <script>
                  const v = document.querySelector('video');
                  v.requestVideoFrameCallback(() => chrome.webview.postMessage(Object.fromEntries([['type','first-frame']])));
                </script>
                """;
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nCache-Control: no-store\r\nContent-Length: {page.Length}\r\nConnection: close\r\n\r\n{page}";
            await client.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes(response));
        }
        catch (IOException) { }
    }

    internal static Task OnDispatcher(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); done.SetResult(); }
                catch (Exception e) { done.SetException(e); }
                finally { dispatcher.InvokeShutdown(); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromMinutes(2));
    }

    private static async Task<string> Measure(int n, int limit, string folder, string origin)
    {
        var profiles = new WebViewProfileService(folder);
        var slots = Enumerable.Range(1, n).ToDictionary(i => i, i => new StreamSlotView(
            new SlotConfiguration(i, profiles.GetGroupForSlot(i)), profiles, new StreamNavigationService()));
        var problems = new List<string>();
        foreach (var slot in slots.Values)
            slot.RecoveryStatusChanged += (_, message) => problems.Add(message);
        var surface = LayoutGridRenderer.Build(RuntimeLayout.Grid(n), slots);
        var window = new Window { Content = surface, Width = 960, Height = 600, ShowInTaskbar = false };
        var browsers = slots.Values.Select(s => (WebView2)s.FindName("Browser")).ToArray();
        try
        {
            using var run = new WorkspaceRestoreRun(limit);
            var active = new HashSet<string>();
            var peak = 0;
            long? first = null;
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            var ready = new HashSet<WebView2>();
            var allReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (var browser in browsers)
            {
                browser.WebMessageReceived += (_, e) =>
                {
                    if (!e.WebMessageAsJson.Contains("first-frame", StringComparison.Ordinal)) return;
                    first ??= timer.ElapsedMilliseconds;
                    if (ready.Add(browser) && ready.Count == n) allReady.TrySetResult();
                };
            }
            TestWindowHost.ShowHidden(window);
            await run.RestoreAsync(slots.Keys.Select(i => new WorkspaceSlot { SlotId = i }), async (s, token) =>
            {
                var slot = slots[s.SlotId];
                Assert.True(active.Add(slot.ProfileGroupId));
                peak = Math.Max(peak, active.Count);
                try
                {
                    await slot.NavigateAsync($"{origin}/{s.SlotId}", "Test", token);
                }
                finally { active.Remove(slot.ProfileGroupId); }
            }, (_, e) => throw e);
            await allReady.Task.WaitAsync(TimeSpan.FromSeconds(12));
            var total = timer.ElapsedMilliseconds;
            process.Refresh();
            var result = $"{first},{total},{run.Results.Values.Count(e => e != null)},{peak},{(process.TotalProcessorTime - cpu).TotalMilliseconds:F0},{process.WorkingSet64 >> 20}";
            Assert.InRange(peak, 1, limit);
            Assert.Equal(n, run.Results.Count);
            var navigations = 0;
            var cores = browsers.Select(b => b.CoreWebView2).ToArray();
            foreach (var core in cores) core.NavigationStarting += (_, _) => navigations++;
            var bounds = slots.Values.Select(Bounds).ToArray();
            browsers[0].Focus();
            var focus = Keyboard.FocusedElement;
            slots[1].SetSwapModeActive(true);
            await Task.Delay(100);
            var popup = (Popup)slots[1].FindName("SwapModePopup");
            var offset = popup.Child.PointToScreen(new Point(popup.Child.RenderSize.Width / 2, popup.Child.RenderSize.Height / 2));
            LayoutGridRenderer.SetFocus(surface, 1);
            await Task.Delay(100);
            slots[1].RefreshOverlayPlacement();
            Assert.True(slots[1].Width > slots[n].Width);
            Assert.NotEqual(offset, popup.Child.PointToScreen(new Point(popup.Child.RenderSize.Width / 2, popup.Child.RenderSize.Height / 2)));
            LayoutGridRenderer.SetFocus(surface, n);
            await Task.Delay(100);
            Assert.True(slots[n].Width > slots[1].Width);
            LayoutGridRenderer.SetFocus(surface, null);
            await Task.Delay(100);
            Assert.Equal(bounds, slots.Values.Select(Bounds));
            Assert.Same(focus, Keyboard.FocusedElement);
            slots[1].SetSwapModeActive(false);
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
            Assert.Equal(cores, browsers.Select(b => b.CoreWebView2));
            var playback = await Task.WhenAll(cores.Select(core => core.ExecuteScriptAsync(
                "Array.from(document.querySelectorAll('video')).some(el => !el.paused && el.currentTime > 0 && el.readyState >= 2)")));
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
            Assert.All(playback, value => Assert.Equal("true", value));
            Assert.Equal(0, navigations);
            return $"{result},{navigations}";
        }
        finally
        {
            var exits = new List<Task>();
            foreach (var group in slots.Values.Where(s => s.IsBrowserInitialized).Select(s => s.ProfileGroupId).Distinct())
            {
                var env = await profiles.GetEnvironmentAsync(profiles.Groups.First(g => g.Id == group));
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                env.BrowserProcessExited += (_, _) => exited.TrySetResult();
                exits.Add(exited.Task);
            }
            window.Close();
            foreach (var b in browsers) b.Dispose();
            await Task.WhenAny(Task.WhenAll(exits), Task.Delay(3000));
        }
    }

    private static Rect Bounds(StreamSlotView s) => new(Canvas.GetLeft(s), Canvas.GetTop(s), s.Width, s.Height);
}
