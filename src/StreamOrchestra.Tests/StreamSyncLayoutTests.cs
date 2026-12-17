using System.Reflection;
using System.Windows.Input;
using System.Xml.Linq;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

public sealed class StreamSyncLayoutTests
{
    [Fact]
    public void MainWindow_SharesCaptionRowAndOnlyPopsUpDelaySettings()
    {
        var document = XDocument.Load(GetAppPath("MainWindow.xaml"));

        Assert.Equal("Button", FindByName(document, "SyncButton").Name.LocalName);
        Assert.Equal("SyncButton_Click", Attribute(FindByName(document, "SyncButton"), "Click"));
        var normal = FindByName(document, "NormalToolbarPanel");
        var sync = FindByName(document, "SyncToolbarPanel");
        Assert.Same(normal.Parent, sync.Parent);
        Assert.Equal("34", Attribute(sync.Parent!, "Height"));
        Assert.Equal("Collapsed", Attribute(sync, "Visibility"));
        Assert.Equal("Right", Attribute(sync, "HorizontalAlignment"));
        foreach (var name in new[] { "CloseButton", "MaximizeRestoreButton", "MinimizeButton" })
        {
            var button = FindByName(document, name);
            Assert.Same(sync.Parent!.Parent, button.Parent);
            Assert.Equal("Right", Attribute(button, "DockPanel.Dock"));
        }

        Assert.All(sync.Descendants().Where(e => e.Name.LocalName is "Button" or "CheckBox"),
            e => Assert.Equal("True", Attribute(e, "WindowChrome.IsHitTestVisibleInChrome")));
        Assert.Contains(sync.Descendants(), element => Attribute(element, "Click") == "SyncCloseButton_Click");
        Assert.Equal("SyncStartStopButton_Click", Attribute(FindByName(document, "SyncStartStopButton"), "Click"));
        var popup = FindByName(document, "SyncDelayPopup");
        Assert.Equal("False", Attribute(popup, "StaysOpen"));
        Assert.Equal("SyncDelayPopup_Closed", Attribute(popup, "Closed"));
        Assert.Contains(FindByName(document, "SyncMinimumSafetySlider"), popup.Descendants());
        Assert.DoesNotContain(popup.Descendants(), element => element.Name.LocalName is "Button" or "CheckBox");
        Assert.Contains("Shift", Attribute(FindByName(document, "SyncControlModeText"), "Text"));

        var elements = document.Descendants().ToList();
        Assert.True(
            elements.IndexOf(FindByName(document, "SyncMinimumSafetyText"))
            < elements.IndexOf(FindByName(document, "SyncMinimumSafetySlider")),
            "The safety-delay text must be initialized before the slider can raise ValueChanged.");

        var code = File.ReadAllText(GetAppPath("MainWindow.Sync.cs"));
        Assert.Contains("SyncMinimumSafetyText is null", code, StringComparison.Ordinal);
        Assert.DoesNotContain("슬롯 {member.SlotId}", code, StringComparison.Ordinal);
        Assert.DoesNotContain("학습 데이터", document.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Key.Left, ModifierKeys.None, -100)]
    [InlineData(Key.Right, ModifierKeys.None, 100)]
    [InlineData(Key.Left, ModifierKeys.Control, -500)]
    [InlineData(Key.Right, ModifierKeys.Control, 500)]
    [InlineData(Key.Left, ModifierKeys.Shift, -1000)]
    [InlineData(Key.Right, ModifierKeys.Shift, 1000)]
    [InlineData(Key.Left, ModifierKeys.Shift | ModifierKeys.Control, -1000)]
    public void ArrowStep_UsesSignedMilliseconds(Key key, ModifierKeys modifiers, int expected)
    {
        var method = typeof(StreamSlotView).GetMethod("GetArrowStep", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal(expected, method.Invoke(null, [key, modifiers]));
    }

    [Theory]
    [InlineData(true, ShortcutAction.Remove, 0x11, true)]
    [InlineData(true, ShortcutAction.Swap, 0x10, true)]
    [InlineData(false, ShortcutAction.Remove, 0x11, false)]
    [InlineData(false, ShortcutAction.Swap, 0x10, false)]
    [InlineData(true, ShortcutAction.Switch, 0x12, false)]
    [InlineData(true, ShortcutAction.Swap, 0x58, false)]
    public void ModifierSuppression_ReservesOnlySyncModifiersDuringEditing(
        bool editing, ShortcutAction action, int key, bool expected)
    {
        var method = typeof(MainWindow).GetMethod("SuppressSyncModifier", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal(expected, method.Invoke(null, [editing, action, key]));
    }

    [Fact]
    public void HiddenCleanup_IsOptionalAndExplicitRemovalWaitsForLayoutConfirmation()
    {
        var document = XDocument.Load(GetAppPath("MainWindow.xaml"));
        var panel = FindByName(document, "SyncHiddenMembersPanel");
        Assert.Equal("Collapsed", Attribute(panel, "Visibility"));
        Assert.Equal("SyncRemoveHiddenMembers_Click", Attribute(panel, "Click"));

        var code = File.ReadAllText(GetAppPath("MainWindow.xaml.cs"));
        var commit = code.IndexOf("private async Task ApplyRemovalAsync", StringComparison.Ordinal);
        var remove = code.IndexOf("await RemoveSyncMembersAsync(removalSlotIds)", StringComparison.Ordinal);
        var refill = code.IndexOf("await RefillTemplateSlotsAsync(template, survivors)", StringComparison.Ordinal);
        Assert.True(commit >= 0 && commit < remove && remove < refill);
    }

    [Theory]
    [InlineData("1.2", 120, false, 1300)]
    [InlineData("-1.2", -120, true, -1700)]
    [InlineData("75", -120, false, 59900)]
    [InlineData("NaN", 120, false, 400)]
    [InlineData("-", -120, true, -200)]
    [InlineData(null, 120, true, 800)]
    public void Wheel_UsesPendingDelayOrFallsBackToStoredValue(string? input, int delta, bool shift, int expected)
    {
        var method = typeof(StreamOrchestra.App.Views.StreamSlotView).GetMethod(
            "GetWheelDelay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal(expected, method.Invoke(null, [300, input, delta, shift]));
    }

    [Fact]
    public void NarrowSlots_ScaleAllDelayControlsTogether()
    {
        var document = XDocument.Load(GetAppViewPath("StreamSlotView.xaml"));
        var controls = FindByName(document, "SyncDelayControls");
        Assert.Equal("Viewbox", controls.Name.LocalName);
        Assert.Equal("DownOnly", Attribute(controls, "StretchDirection"));
        var actions = controls.Descendants().Where(element => element.Name.LocalName is "TextBox" or "Button").ToList();
        Assert.Equal(7, actions.Count);
        Assert.All(actions, action => Assert.Null(Attribute(action, "Visibility")));
        var code = File.ReadAllText(GetAppViewPath("StreamSlotView.Sync.cs"));
        Assert.DoesNotContain("SlotBorder.ActualWidth < 360", code);
        Assert.Contains("Math.Max(0, SlotBorder.ActualWidth - 16)", code);
    }

    [Fact]
    public void StreamSlotView_UsesPopupForSyncBadgeAboveWebView()
    {
        var document = XDocument.Load(GetAppViewPath("StreamSlotView.xaml"));
        var popup = FindByName(document, "SyncStatusPopup");

        Assert.Equal("Popup", popup.Name.LocalName);
        Assert.Equal("True", Attribute(popup, "IsHitTestVisible"));
        Assert.Equal("True", Attribute(popup, "StaysOpen"));
        Assert.Contains("SlotBorder", Attribute(popup, "PlacementTarget"));
        Assert.Equal("SyncControls_PreviewMouseLeftButtonDown",
            Attribute(FindByName(document, "SyncStatusBorder"), "PreviewMouseLeftButtonDown"));
        Assert.Equal("SyncControls_PreviewMouseWheel", Attribute(FindByName(document, "SyncStatusBorder"), "PreviewMouseWheel"));
        Assert.Equal("TextBox", FindByName(document, "SyncDelayInput").Name.LocalName);
        Assert.Equal("SyncAddButton_Click", Attribute(FindByName(document, "SyncAddButton"), "Click"));
        var controls = FindByName(document, "SyncDelayControls");
        Assert.Equal("DownOnly", Attribute(controls, "StretchDirection"));
        Assert.Equal(["-500", "-100", "100", "500"], controls.Descendants()
            .Where(element => Attribute(element, "Click") == "SyncStep_Click")
            .Select(element => Attribute(element, "Tag")).ToArray());
        Assert.Contains(controls.Descendants(), element => Attribute(element, "Click") == "SyncRemove_Click");
        Assert.Contains(controls.Descendants(), element => Attribute(element, "Click") == "SyncReset_Click");

        var coordinatorCode = File.ReadAllText(GetAppServicePath("StreamSyncCoordinator.cs"));
        Assert.Contains("SYNC · {streamName}", coordinatorCode, StringComparison.Ordinal);
        Assert.DoesNotContain("SYNC · {FormatError", coordinatorCode, StringComparison.Ordinal);

        var bridgeCode = File.ReadAllText(GetAppViewPath("StreamSlotView.Sync.cs"));
        Assert.Contains("streamName: identity.name", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("SyncDisplayName", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("requestVideoFrameCallback", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("new WeakMap()", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("sourceVideo !== selectedVideo", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("frameAgeMilliseconds", bridgeCode, StringComparison.Ordinal);
        Assert.DoesNotContain("getVideoPlaybackQuality", bridgeCode, StringComparison.Ordinal);
        Assert.DoesNotContain("navigator.connection", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("[\"waiting\", \"stalled\", \"error\", \"seeking\", \"seeked\", \"ratechange\"]", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("stream-sync-command-result", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("seeked-timeout", bridgeCode, StringComparison.Ordinal);
        Assert.DoesNotContain("Network.enable", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("SetPopupNotTopmost(SyncStatusPopup)", bridgeCode, StringComparison.Ordinal);
        Assert.Contains("QueueSyncBadgeZOrderCorrection", bridgeCode, StringComparison.Ordinal);

        var slotCode = File.ReadAllText(GetAppViewPath("StreamSlotView.xaml.cs"));
        Assert.Contains("HwndNotTopmost", slotCode, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rate-assigned", "rate-assigned")]
    [InlineData("seek-assigned", "seek-assigned")]
    [InlineData("pause-requested", "pause-requested")]
    [InlineData("resume-requested", "resume-requested")]
    [InlineData("reset-rate-assigned", "reset-rate-assigned")]
    [InlineData(" RATE-ASSIGNED ", "rate-assigned")]
    [InlineData("unexpected-outcome", "command-failed")]
    [InlineData(null, "command-failed")]
    public void StreamSlotView_PreservesAppliedCommandSuccessOutcomes(
        string? outcome,
        string expected)
    {
        var method = typeof(StreamOrchestra.App.Views.StreamSlotView).GetMethod(
            "NormalizeCommandOutcome",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        Assert.NotNull(method);
        Assert.Equal(expected, method!.Invoke(null, [outcome]));
    }

    private static XElement FindByName(XDocument document, string name)
    {
        return document.Descendants().Single(element =>
            element.Attributes().Any(attribute =>
                attribute.Name.LocalName == "Name" && attribute.Value == name));
    }

    private static string? Attribute(XElement element, string name)
    {
        return element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == name)?.Value;
    }

    private static string GetAppPath(string name) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "StreamOrchestra.App", name));

    private static string GetAppViewPath(string name) => Path.Combine(GetAppPath("Views"), name);

    private static string GetAppServicePath(string name) => Path.Combine(GetAppPath("Services"), name);
}
