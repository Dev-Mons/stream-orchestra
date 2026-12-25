namespace StreamOrchestra.App.Models;

public enum QualityPreset { Uniform, Highest, Balanced, PowerSaving, LowLoad }

public sealed record PlaybackSettings
{
    public bool GlobalMute { get; init; }
    public bool MuteNew { get; init; }
    public bool FollowSelection { get; init; }
    public int BackgroundPercent { get; init; }
    public int? SoloId { get; init; }
    public QualityPreset Preset { get; init; }

    internal PlaybackSettings Normalize() => this with
    {
        BackgroundPercent = BackgroundPercent is 10 or 15 or 20 ? BackgroundPercent : 0,
        SoloId = SoloId is >= 1 and <= 16 ? SoloId : null,
        Preset = Enum.IsDefined(Preset) ? Preset : QualityPreset.Uniform
    };
}

public sealed record ChannelSettings
{
    public bool Pinned { get; init; }
    public int Group { get; init; }
    public bool Representative { get; init; }
    public string? QualityPin { get; init; }

    internal ChannelSettings Normalize() => this with
    {
        Group = Group is >= 1 and <= 16 ? Group : 0,
        Representative = Group is >= 1 and <= 16 && Representative,
        QualityPin = QualityPin is "q1440" or "original" or "hd4k" or "hd" or "sd" ? QualityPin : null
    };
}
