using System.IO;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal readonly record struct RecordingSummary(int Connecting, int Recording, int Stopping, int Problems)
{
    public int Active => Connecting + Recording + Stopping;
    public string Text => $"연결 중 {Connecting} · 녹화 중 {Recording} · 정리 중 {Stopping} · 실패/확인 필요 {Problems}";

    public static RecordingSummary Count(IEnumerable<RecordingSessionState> states)
    {
        var counts = states.CountBy(state => state).ToDictionary();
        return new(counts.GetValueOrDefault(RecordingSessionState.Connecting),
            counts.GetValueOrDefault(RecordingSessionState.Recording),
            counts.GetValueOrDefault(RecordingSessionState.Stopping),
            counts.GetValueOrDefault(RecordingSessionState.Failed));
    }
}

internal record FileSample(string Path, long Bytes);
internal record DriveSpace(long Free, long Total);
internal record DriveEstimate(string Root, DriveSpace? Space, double? Seconds, int WarningLevel, bool Notify)
{
    public string Remaining => Seconds is double seconds
        ? $"약 {Math.Floor(seconds / 3600):0}시간 {Math.Floor(seconds % 3600 / 60):0}분"
        : "추정 불가";
}

internal sealed class RecordingMonitor
{
    private Dictionary<string, FileSample> previous = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> warnings = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset last;
    private string? folder;

    public IReadOnlyList<DriveEstimate> Sample(DateTimeOffset now, string outputFolder,
        IEnumerable<FileSample> files, Func<string, DriveSpace?> readSpace)
    {
        if (!string.Equals(folder, outputFolder, StringComparison.OrdinalIgnoreCase))
        {
            previous.Clear();
            warnings.Clear();
            folder = outputFolder;
        }

        var elapsed = (now - last).TotalSeconds;
        // Connecting jobs without an output path share the folder as an unknown sample.
        var current = files.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var groups = current.Values.ToLookup(f => Path.GetPathRoot(f.Path)!, StringComparer.OrdinalIgnoreCase);
        var roots = groups.Select(g => g.Key).Prepend(Path.GetPathRoot(outputFolder) ?? "")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var estimates = new List<DriveEstimate>();
        foreach (var root in roots)
        {
            var space = readSpace(root);
            double growth = 0;
            var complete = elapsed > 0;
            foreach (var file in groups[root])
            {
                if (previous.TryGetValue(file.Path, out var old) && old.Bytes >= 0 && file.Bytes >= old.Bytes)
                    growth += file.Bytes - old.Bytes;
                else
                    complete = false;
            }

            double? seconds = space != null && complete && growth > 0 ? space.Free * elapsed / growth : null;
            var prior = warnings.GetValueOrDefault(root);
            var level = space is null ? prior :
                space.Free <= (1L << 30) ? 2 : space.Free <= (5L << 30) ? 1 : 0;
            estimates.Add(new(root, space, seconds, level, level > prior));
            warnings[root] = level;
        }
        previous = current;
        last = now;
        return estimates;
    }
}
