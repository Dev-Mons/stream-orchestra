namespace StreamOrchestra.App.Models;

// When stderr contains multiple diagnostics, terminal causes outrank transient ones.
internal enum RecordingFailure
{
    Unknown, Transient, Ended, Authentication, Protected, Permission, DiskFull
}

public enum RecordingCompletion
{
    Completed,
    Stopped,
    Failed
}

public enum RecordingOutputStatus
{
    Unverified,
    Missing,
    Empty,
    Partial,
    Verified,
    ExecutionFailed,
    AuthenticationRequired,
    Protected
}

public sealed record RecordingResult(RecordingCompletion Completion, int ExitCode, string Message)
{
    internal static RecordingResult ProtectedBroadcast(int exitCode) =>
        new(RecordingCompletion.Failed, exitCode, "SOOP에서 DRM으로 보호하는 방송입니다. 이 앱에서는 녹화할 수 없습니다.")
        {
            Failure = RecordingFailure.Protected,
            OutputStatus = RecordingOutputStatus.Protected
        };

    public RecordingOutputStatus OutputStatus { get; init; }
    public string? OutputPath { get; init; }
    public long Bytes { get; init; }
    public bool Forced { get; init; }
    internal RecordingFailure Failure { get; init; }
}
