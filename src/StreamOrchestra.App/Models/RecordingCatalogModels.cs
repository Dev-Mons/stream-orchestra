namespace StreamOrchestra.App.Models;

internal sealed record RecordingHighlight(Guid Id, DateTimeOffset MarkedAt, string Memo,
    IReadOnlyList<RecordingHighlightPoint> Points)
{
    internal bool Matches(string query) => Memo.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
}

internal sealed record RecordingHighlightPoint(Guid JobId, string CatalogId, string DisplayName,
    string OutputPath, int Segment, TimeSpan Elapsed)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Position => $"약 {(int)Elapsed.TotalHours:00}:{Elapsed.Minutes:00}:{Elapsed.Seconds:00}";
}

internal readonly record struct HighlightSample(Guid JobId, string CatalogId, string DisplayName,
    string OutputPath, long Bytes);

public sealed record RecordingCatalogItem(
    string Id,
    string StreamUrl,
    string DisplayName,
    string DetailTitle,
    string QualityId,
    string? ThumbnailPath,
    bool RequiresCredentials,
    string? Username,
    DateTimeOffset AddedAt)
{
    public RecordingSchedule? Schedule { get; init; }
}

// Only the user's intent is persisted. A saved schedule never implies permission to run.
public sealed record RecordingSchedule(
    DateTimeOffset? StartAt, DateTimeOffset? EndAt, int? MaxMinutes, string OutputFolder)
{
    internal const int MaximumMinutes = 7 * 24 * 60;
    internal TimeSpan? MaxDuration => MaxMinutes is >= 1 and <= MaximumMinutes
        ? TimeSpan.FromMinutes(MaxMinutes.Value) : null;

    internal bool IsValid => System.IO.Path.IsPathFullyQualified(OutputFolder ?? "") &&
        (StartAt is null && EndAt is null && MaxDuration is not null ||
         StartAt is not null && EndAt > StartAt && MaxMinutes is null);

    internal string Description => StartAt is { } start
        ? $"{start:yyyy-MM-dd HH:mm 'UTC'zzz} ~ {EndAt:yyyy-MM-dd HH:mm 'UTC'zzz}"
        : $"방송 시작 대기 · 최대 {MaxMinutes}분";
}

public sealed record RecordingCatalogState(
    string OutputFolder,
    IReadOnlyList<RecordingCatalogItem> Items);

public sealed record SoopStreamMetadata(
    string DisplayName,
    string Title,
    string? ThumbnailUrl);

public sealed record SoopResolvedStreamMetadata(
    string DisplayName,
    string Title,
    string? ThumbnailPath);
