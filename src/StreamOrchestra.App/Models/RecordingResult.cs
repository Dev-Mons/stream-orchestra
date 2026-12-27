namespace StreamOrchestra.App.Models;

// When stderr contains multiple diagnostics, terminal causes outrank transient ones.
internal enum RecordingFailure
{
    Unknown, Transient, Ended, Authentication, Permission, DiskFull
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
    AuthenticationRequired
}

public sealed record RecordingResult(RecordingCompletion Completion, int ExitCode, string Message)
{
    public RecordingOutputStatus OutputStatus { get; init; }
    public string? OutputPath { get; init; }
    public long Bytes { get; init; }
    public bool Forced { get; init; }
    internal RecordingFailure Failure { get; init; }
}
