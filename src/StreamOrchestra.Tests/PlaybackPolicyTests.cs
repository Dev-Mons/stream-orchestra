using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Wpf;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public class PlaybackPolicyTests(DesktopDispatcher desktop)
{
    [Fact]
    public void LegacyAndInvalidSettingsStayUniform()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<AppState>("{}")!;
        Assert.Equal(new PlaybackSettings(), legacy.Playback);
        Assert.Null(new WorkspaceSlot().Channel.QualityPin);
        Assert.Equal(new PlaybackSettings(), new PlaybackSettings
            { Preset = (QualityPreset)42, SoloId = 55, BackgroundPercent = 99 }.Normalize());
        Assert.Equal(new ChannelSettings(), new ChannelSettings
            { QualityPin = "invalid", Group = -1, Representative = true }.Normalize());
    }

    [Fact]
    public async Task DoubleMuteReloadMixerAndRestart()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var lifetime = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            try
            {
                while (true) _ = RestoreExperimentTests.Respond(await listener.AcceptTcpClientAsync(lifetime.Token));
            }
            catch (OperationCanceledException) { }
        });
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var storage = new PresetStorageService(dir.FullName);
            var recordings = new RecordingCatalogStorageService(dir.FullName);
            recordings.Save(new(dir.FullName, [new("id", "https://play.sooplive.com/channel/123", "test",
                "test", "540", null, false, null, DateTimeOffset.UtcNow)]));
            var original = File.ReadAllBytes(recordings.CatalogFilePath);
            await desktop.Run(async () =>
            {
                MainWindow Open()
                {
                    var w = new MainWindow(new WebViewProfileService(dir.FullName), storage);
                    ((ContentControl)w.FindName("ExplorerHost")).Content = null;
                    TestWindowHost.ShowHidden(w);
                    return w;
                }
                var window = Open();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                object? Call(string method, params object[] args) =>
                    typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, args);
                StreamSlotView[] Slots() => ((Canvas)((Grid)window.FindName("SlotsGrid")).Children[0]).Children
                    .OfType<StreamSlotView>().OrderBy(s => s.SlotId).ToArray();
                static WebView2 Browser(StreamSlotView s) => (WebView2)s.FindName("Browser");
                void KeyPress(Key key, bool repeat = false)
                {
                    var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    if (repeat) typeof(KeyEventArgs).GetField("_isRepeat", flags)!.SetValue(e, true);
                    Assert.Equal(repeat, e.IsRepeat);
                    window.RaiseEvent(e);
                    Assert.True(e.Handled);
                }
                Call("StartLayout", 4);
                var slots = Slots();
                int[] volumes = [80, 20, 0, 40];
                void Expect(params int[] expected) => Assert.Equal(expected, slots.Select(s => s.EffectiveVolume));
                void Close()
                {
                    window.Close();
                    foreach (var s in slots) Browser(s).Dispose();
                }
                try
                {
                    foreach (var s in slots) s.SetVolumePercentSilently(volumes[s.SlotId - 1]);
                    KeyPress(Key.M);
                    KeyPress(Key.M, true);
                    Assert.All(slots, s => Assert.Equal(0, s.ConfiguredVolume));
                    Expect(0, 0, 0, 0);
                    foreach (var s in slots) s.SetVolumePercentSilently(volumes[s.SlotId - 1]);
                    Call("SetPlayback", new PlaybackSettings { GlobalMute = true });
                    Expect(0, 0, 0, 0);
                    foreach (var s in slots)
                    {
                        await s.NavigateAsync($"http://{listener.LocalEndpoint}/{s.SlotId}", $"channel {s.SlotId}");
                        Assert.True(Browser(s).CoreWebView2.IsMuted);
                    }
                    var player = Browser(slots[0]).CoreWebView2;
                    var leaked = false;
                    player.IsMutedChanged += (_, _) => leaked |= !player.IsMuted;
                    await slots[0].ReloadAsync();
                    var workspace = (WorkspacePreset)Call("CaptureWorkspace", "test", "test")!;
                    Assert.True(await (Task<bool>)Call("ApplyWorkspaceAsync", workspace, true)!);
                    Assert.False(leaked);
                    Assert.All(slots, s => Assert.True(Browser(s).CoreWebView2.IsMuted));
                    Call("SetPlayback", new PlaybackSettings { GlobalMute = false });
                    Expect(80, 20, 0, 40);
                    await Until(() => !player.IsMuted);
                    Assert.True(Browser(slots[2]).CoreWebView2.IsMuted);
                    Assert.Equal("0.8", await player.ExecuteScriptAsync("document.querySelector('video').volume"));

                    Call("OpenMixer_Click", window, new RoutedEventArgs());
                    var mixer = window.OwnedWindows.OfType<MixerWindow>().Single();
                    Grid Row(int id) => (Grid)mixer.Rows.Children[id];
                    var slider = (Slider)Row(1).Children[1];
                    slider.Value = 70;
                    Assert.Equal(70, slots[0].ConfiguredVolume);
                    await player.ExecuteScriptAsync("chrome.webview.postMessage({type:'slot-wheel',deltaY:-1})");
                    await Until(() => slider.Value == 80);
                    var sync = new SyncGroupPreset { Members =
                        [new SyncMemberPreset { SlotId = 1 }, new SyncMemberPreset { SlotId = 4 }] };
                    await (Task)Call("ApplySyncPresetAsync", sync, CancellationToken.None)!;
                    var follow = new PlaybackSettings { FollowSelection = true };
                    mixer.Follow.IsChecked = true;
                    mixer.Follow.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Expect(80, 0, 0, 0);
                    mixer.BackgroundGain.SelectedIndex = 2;
                    Expect(80, 3, 0, 6);
                    Call("SelectSlot", slots[1]);
                    Expect(12, 20, 0, 6);
                    Call("SetChannel", slots[3], new ChannelSettings { Pinned = true, QualityPin = "sd" });
                    Call("SetPlayback", follow with { SoloId = 1 });
                    Expect(80, 0, 0, 40);
                    mixer.Global.IsChecked = true;
                    mixer.Global.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Expect(0, 0, 0, 0);
                    mixer.Global.IsChecked = false;
                    mixer.Global.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Expect(80, 0, 0, 40);
                    slots[3].SetMuted(true);
                    Expect(80, 0, 0, 0);
                    slots[3].SetMuted(false);
                    Call("SetChannel", slots[0], new ChannelSettings { Group = 2 });
                    Call("SetChannel", slots[1], new ChannelSettings { Group = 2, Representative = true });
                    Assert.Equal(new[] { 1, 4 }, ((SyncGroupPreset)Call("CaptureSyncPreset")!).Members.Select(m => m.SlotId));
                    var policy = new PlaybackSettings { Preset = QualityPreset.Balanced, MuteNew = true };
                    Call("SetPlayback", policy);
                    Expect(0, 20, 0, 40);
                    await Until(() => slots[3].PreferredQuality == "sd" && slots[1].PreferredQuality == "original");
                    Call("ToggleFocus");
                    foreach (var index in new[] { 0, 2, 1, 0 }) Call("SelectSlot", slots[index]);
                    Assert.Equal("hd4k", slots[0].PreferredQuality);
                    Assert.Equal("original", slots[1].PreferredQuality);
                    await Until(() => slots[0].PreferredQuality == "original" && slots[1].PreferredQuality == "hd4k");
                    Assert.Equal("sd", slots[3].PreferredQuality);
                    Call("ToggleFocus");
                    await (Task)Call("SwapSlotStreamsAsync", slots[0], slots[1])!;
                    Assert.False(slots[0].IsMuted);
                    Assert.False(slots[1].IsMuted);
                    await (Task)Call("LoadDroppedStreamIntoSlotAsync", slots[2], $"http://{listener.LocalEndpoint}/new", "new")!;
                    Assert.True(slots[2].IsMuted);
                    ISyncAudioSource source = slots[0];
                    source.SetSyncAudioCapture(true);
                    var chunks = new List<SyncAudioChunk>();
                    source.SyncAudioChunkReceived += (_, c) => chunks.Add(c);
                    // Loopback pages cannot send trusted SOOP messages. Inject at the PCM receiver.
                    var receive = typeof(StreamSlotView).GetMethod("ReceiveSyncAudio", flags)!;
                    var packet = System.Text.Json.JsonSerializer.Deserialize(
                        """{"AudioPcm":"AQD//w==","AudioSequence":123}""", receive.GetParameters()[1].ParameterType);
                    void Sample()
                    {
                        var count = chunks.Count;
                        receive.Invoke(slots[0], [null, packet]);
                        Assert.Equal(count + 1, chunks.Count);
                        Assert.Equal(new short[] { 1, -1 }, chunks.Last().Samples);
                    }
                    Sample();
                    Call("SetPlayback", policy with { FollowSelection = true, BackgroundPercent = 10 });
                    Call("SetChannel", slots[0], new ChannelSettings { Group = 2, Representative = true });
                    Call("SelectSlot", slots[1]);
                    Expect(8, 0, 0, 40);
                    Sample();
                    Call("ApplyShortcutSettings", new ShortcutSettings().With(ShortcutAction.MuteAll, ShortcutKey.Create('Q', "Q")));
                    mixer.Global.IsChecked = true;
                    mixer.Global.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Expect(0, 0, 0, 0);
                    Sample();
                    Close();
                    var saved = storage.LoadAppState()!;
                    Assert.True(saved.Playback.GlobalMute);
                    Assert.Equal(volumes, saved.LastSession!.Slots.Take(4).Select(s => s.VolumePercent));
                    await Task.Delay(800);
                    window = Open();
                    slots = Slots();
                    await Until(() => (bool)typeof(MainWindow).GetProperty("CanSaveSession", flags)!.GetValue(window)!);
                    Assert.All(slots, s => Assert.True(Browser(s).CoreWebView2.IsMuted));
                    var button = (Button)window.FindName("MuteAllButton");
                    Assert.Equal("전체 볼륨 0%", button.Content.ToString());
                    Assert.Contains("(Q)", button.ToolTip.ToString());
                    Assert.Equal("sd", slots[3].PreferredQuality);
                    Assert.Equal("hd4k", slots[0].PreferredQuality);
                    Assert.Equal("original", slots[1].PreferredQuality);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.All(slots, s => Assert.Equal(0, s.ConfiguredVolume));
                    Expect(0, 0, 0, 0);
                    slots[3].SetVolumePercentSilently(50);
                    Expect(0, 0, 0, 50);
                    KeyPress(Key.Q);
                    Assert.All(slots, s => Assert.Equal(0, s.ConfiguredVolume));
                    Expect(0, 0, 0, 0);
                    Assert.Equal(original, File.ReadAllBytes(recordings.CatalogFilePath));
                    Assert.Equal("540", recordings.Load("").Items.Single().QualityId);
                }
                finally { if (window.IsVisible) Close(); }
            });
        }
        finally
        {
            lifetime.Cancel();
            await server;
            await Task.Delay(1200);
            DesktopCleanup.Delete(dir);
        }
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready()) await Task.Delay(30, timeout.Token);
    }
}
