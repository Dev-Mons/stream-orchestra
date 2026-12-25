using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal readonly record struct VolumePolicy(int Configured, bool Muted = false, int Gain = 100)
{
    public int Setting => Math.Clamp(Configured, 0, 100);
    public int Output => Muted ? 0 : (Setting * Math.Clamp(Gain, 0, 100) + 50) / 100;

    public int Wheel(double delta, bool fine) =>
        Math.Clamp(Setting - Math.Sign(delta) * (fine ? 5 : 10), 0, 100);
}

internal enum CloseAction { Allow, Wait, Confirm }

internal static class SessionPolicy
{
    public static int Gain(PlaybackSettings settings, ChannelSettings channel, int id, int? selected,
        IReadOnlyDictionary<int, int> representatives)
    {
        if (settings.GlobalMute) return 0;
        if (channel.Pinned) return 100;
        if (settings.SoloId is int solo) return solo == id ? 100 : 0;
        if (representatives.TryGetValue(channel.Group, out var leader) && leader != id) return 0;
        return settings.FollowSelection && selected.HasValue && selected != id
            ? settings.BackgroundPercent : 100;
    }

    public static string Quality(QualityPreset preset, bool primary, string uniform, string? pin) =>
        pin ?? (preset switch
        {
            QualityPreset.Highest => primary ? "q1440" : "original",
            QualityPreset.Balanced => primary ? "original" : "hd4k",
            QualityPreset.PowerSaving => primary ? "original" : "hd",
            QualityPreset.LowLoad => primary ? "hd4k" : "sd",
            _ => uniform
        });

    public static bool CanSave(bool closed, bool ready, WorkspaceRestoreRun? run) =>
        !closed && ready && run?.Finished != false;

    public static CloseAction Closing(bool approved, bool pending, bool active) =>
        approved ? CloseAction.Allow :
        pending ? CloseAction.Wait :
        active ? CloseAction.Confirm : CloseAction.Allow;
}
