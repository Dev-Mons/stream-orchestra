namespace StreamOrchestra.App.Models;

public sealed class WorkspaceSlot
{
    public ChannelSettings Channel { get; init; } = new();

    public int SlotId { get; init; }

    public string StreamName { get; init; } = "";

    public string StreamUrl { get; init; } = "about:blank";

    public bool Muted { get; init; }

    public int VolumePercent { get; init; } = 100;

    public string ProfileGroupId { get; init; } = "";
}
