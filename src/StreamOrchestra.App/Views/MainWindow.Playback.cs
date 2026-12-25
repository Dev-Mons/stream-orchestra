using System.Windows;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.App;

public partial class MainWindow
{
    private PlaybackSettings _playback = new();
    private MixerWindow? _mixer;
    private CancellationTokenSource? _qualityDelay;

    private void OpenMixer_Click(object sender, RoutedEventArgs e)
    {
        if (_mixer != null) { _mixer.Activate(); return; }
        _mixer = new MixerWindow(_slots, () => _playback, SetPlayback, SetChannel,
            slot => _selectedLayout?.Slots.Any(s => s.SlotId == slot.SlotId) == true,
            () => _selectedSlot?.SlotId) { Owner = this };
        _mixer.Closed += (_, _) => _mixer = null;
        _mixer.PreviewKeyDown += (_, key) =>
        {
            if (ShortcutKeyResolver.TryResolveVirtualKey(key, out var code) &&
                _shortcutSettings.GetAction(code) == ShortcutAction.MuteAll)
                HandleShortcutKeyEvent(key, true, key.IsRepeat);
        };
        _mixer.Show();
    }

    private void ToggleGlobalMute()
    {
        SetPlayback(_playback with { GlobalMute = !_playback.GlobalMute });
        ShowCenterVolumeIndicator(_playback.GlobalMute
            ? $"음소거 중 · {_shortcutSettings.MuteAllKey.Name} 해제" : "전체 음소거 해제");
    }

    private void SetPlayback(PlaybackSettings value)
    {
        var changed = value.Preset != _playback.Preset;
        _playback = value;
        UpdateMuteAllTooltip();
        RefreshListening();
        if (changed)
        {
            RefreshQualityMenuChecks();
            RefreshQualityResults();
            ScheduleQuality();
        }
    }

    private void SetChannel(StreamSlotView slot, ChannelSettings channel)
    {
        var changed = channel.QualityPin != slot.Channel.QualityPin;
        slot.Channel = channel.Normalize();
        if (slot.Channel.Representative)
            foreach (var other in _slots.Where(s => s != slot && s.Channel.Group == slot.Channel.Group))
                other.Channel = other.Channel with { Representative = false };
        RefreshListening();
        if (changed) ScheduleQuality();
    }

    private static void RestoreChannel(StreamSlotView slot, WorkspaceSlot target)
    {
        slot.Channel = target.Channel;
        slot.SetMuted(target.Muted);
        slot.SetVolumePercentSilently(target.VolumePercent);
    }

    private void RefreshListening()
    {
        var visible = _selectedLayout?.Slots.Select(s => s.SlotId).ToHashSet();
        var representatives = _slots.Where(s => s.Channel.Representative && visible?.Contains(s.SlotId) == true)
            .GroupBy(s => s.Channel.Group).ToDictionary(g => g.Key, g => g.First().SlotId);
        var settings = _playback.SoloId is int solo && visible?.Contains(solo) != true
            ? _playback with { SoloId = null } : _playback;
        foreach (var slot in _slots)
            slot.SetListeningGain(SessionPolicy.Gain(settings, slot.Channel, slot.SlotId,
                _selectedSlot?.SlotId, representatives));
        _mixer?.Refresh();
        QueueAppStateSave();
    }

    private string QualityFor(StreamSlotView slot)
    {
        slot.AllowFallback = _playback.Preset != QualityPreset.Uniform || slot.Channel.QualityPin != null;
        var primary = _selectedSlot?.SlotId ?? _selectedLayout?.Slots.FirstOrDefault()?.SlotId;
        return SessionPolicy.Quality(_playback.Preset, slot.SlotId == primary,
            GetQualityKey(AudibleQualityComboBox), slot.Channel.QualityPin);
    }

    private async void ScheduleQuality()
    {
        _qualityDelay?.Cancel();
        using var delay = _qualityDelay = new CancellationTokenSource();
        try { await Task.Delay(450, delay.Token); }
        catch (OperationCanceledException) { return; }
        finally { if (_qualityDelay == delay) _qualityDelay = null; }
        if (_closed) return;
        foreach (var slot in GetVisibleNonBlankSlots())
        {
            var previousFallback = slot.AllowFallback;
            var key = QualityFor(slot);
            if (slot.PreferredQuality != key || previousFallback != slot.AllowFallback)
                _ = slot.ApplyQualityAsync(key);
        }
    }
}
