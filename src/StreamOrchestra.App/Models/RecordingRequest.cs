namespace StreamOrchestra.App.Models;

public sealed record RecordingRequest(
    string StreamUrl,
    string OutputFolder,
    string QualityId,
    DateTimeOffset StartedAt,
    string? Username = null,
    [property: System.Text.Json.Serialization.JsonIgnore] string? Password = null)
{
    internal bool Scheduled { get; init; }
}
