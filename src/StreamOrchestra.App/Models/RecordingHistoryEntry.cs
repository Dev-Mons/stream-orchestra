using System.Text.Json.Serialization;

namespace StreamOrchestra.App.Models;

internal enum RecordingHistoryStatus
{
    Recording, Finalizing, Completed, Stopped, Partial, NeedsVerification, Recoverable, Missing, Failed, Rechecked
}

internal sealed record RecordingHistoryEntry(
    Guid Id, string CatalogId, string StreamUrl, string DisplayName, string DetailTitle,
    string QualityId, string OutputFolder, DateTimeOffset StartedAt)
{
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset? InterruptionDetectedAt { get; init; }
    public RecordingHistoryStatus Status { get; init; }
    public string? OutputPath { get; init; }
    public long? Bytes { get; init; }
    public string Message { get; init; } = "방송 연결 및 녹화 진행 중";
    public RecordingResult? Result { get; init; }

    [JsonIgnore]
    public bool IsActive => Status is RecordingHistoryStatus.Recording or RecordingHistoryStatus.Finalizing;
    [JsonIgnore]
    public bool CanManage => !IsActive;
    [JsonIgnore]
    public bool CanRecheck => CanManage && Result?.OutputStatus != RecordingOutputStatus.Protected;
    [JsonIgnore]
    public bool NeedsAttention => !IsActive && Status is not (RecordingHistoryStatus.Completed
        or RecordingHistoryStatus.Stopped or RecordingHistoryStatus.Rechecked);
    [JsonIgnore]
    public string StatusLabel => Status switch
    {
        RecordingHistoryStatus.Recording => "진행 중",
        RecordingHistoryStatus.Finalizing => "정리 중",
        RecordingHistoryStatus.Completed => "정상 완료",
        RecordingHistoryStatus.Stopped => "중지 후 저장",
        RecordingHistoryStatus.Partial => "부분 저장",
        RecordingHistoryStatus.NeedsVerification => "검증 필요",
        RecordingHistoryStatus.Recoverable => "복구 가능",
        RecordingHistoryStatus.Missing => "파일 없음",
        RecordingHistoryStatus.Rechecked => "재검사 통과",
        RecordingHistoryStatus.Failed when Result?.OutputStatus == RecordingOutputStatus.Protected => "DRM 보호 · 녹화 불가",
        _ => "실패"
    };
    [JsonIgnore]
    public string TimeLabel => $"{StartedAt:yyyy-MM-dd HH:mm:ss}" +
        (InterruptionDetectedAt is { } detected ? $" · 중단 감지 {detected:yyyy-MM-dd HH:mm:ss}" :
         FinishedAt is { } end ? $" ~ {end:yyyy-MM-dd HH:mm:ss}" : "");
    [JsonIgnore]
    public string FileLabel => (Bytes is long size ? $"{size:N0} B · " : "") + (OutputPath ?? OutputFolder);
}
