using System.Collections.ObjectModel;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal sealed class RecordingHighlightService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = true
    };

    private sealed record Segment(string Path, int Number, long FirstWrite, long Bytes);
    private readonly Dictionary<Guid, Segment> _segments = [];
    private readonly TimeProvider _clock;
    private readonly string _file;
    private readonly ObservableCollection<RecordingHighlight> _items;
    public ReadOnlyObservableCollection<RecordingHighlight> Items { get; }
    public string? LoadError { get; }

    public RecordingHighlightService(string dataFolder, TimeProvider clock)
    {
        _clock = clock;
        _file = Path.Combine(dataFolder, "recording-highlights.json");
        try
        {
            _items = new(JsonFileStorage.LoadList<RecordingHighlight>(_file, Options)
                .Where(m => m.Memo != null && m.Points is { Count: > 0 } &&
                    m.Points.All(p => p != null && !string.IsNullOrWhiteSpace(p.OutputPath))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Do not overwrite unread markers or block unrelated recording controls.
            LoadError = "하이라이트를 읽을 수 없습니다. 파일 접근 권한을 확인하고 녹화 창을 다시 열어 주세요.";
            _items = [];
        }
        Items = new(_items);
    }

    // Session start includes connecting. Each file's first observed nonempty sample
    // starts its own monotonic clock, even when a writer truncates and reuses a path.
    public void Observe(Guid id, string? path, long bytes)
    {
        if (path == null || bytes < 0) return;
        if (bytes == 0 && !_segments.ContainsKey(id)) return;
        Observe(id, path, bytes, _clock.GetTimestamp());
    }

    private Segment Observe(Guid id, string path, long bytes, long timestamp)
    {
        _segments.TryGetValue(id, out var previous);
        var current = previous != null && previous.Bytes > 0 && bytes >= previous.Bytes &&
            string.Equals(previous.Path, path, StringComparison.OrdinalIgnoreCase)
            ? previous with { Bytes = bytes }
            : new Segment(path, (previous?.Number ?? 0) + (bytes > 0 ? 1 : 0), timestamp, bytes);
        _segments[id] = current;
        return current;
    }

    public RecordingHighlight? Mark(IEnumerable<HighlightSample> samples, string memo)
    {
        if (LoadError != null) throw new IOException(LoadError);
        var at = _clock.GetLocalNow();
        var timestamp = _clock.GetTimestamp();
        var points = new List<RecordingHighlightPoint>();
        foreach (var sample in samples)
        {
            if (sample.JobId == Guid.Empty || sample.Bytes <= 0 || string.IsNullOrWhiteSpace(sample.OutputPath))
                continue;
            var segment = Observe(sample.JobId, sample.OutputPath, sample.Bytes, timestamp);
            points.Add(new(sample.JobId, sample.CatalogId, sample.DisplayName, sample.OutputPath,
                segment.Number, _clock.GetElapsedTime(segment.FirstWrite, timestamp)));
        }
        if (points.Count == 0) return null;
        var marker = new RecordingHighlight(Guid.NewGuid(), at, memo.Trim(), points);
        JsonFileStorage.Save(_file, _items.Prepend(marker), Options);
        _items.Insert(0, marker);
        return marker;
    }

    public void EditMemo(Guid id, string memo)
    {
        var index = _items.IndexOf(_items.First(m => m.Id == id));
        var updated = _items[index] with { Memo = memo.Trim() };
        JsonFileStorage.Save(_file, _items.Select((m, i) => i == index ? updated : m), Options);
        _items[index] = updated;
    }

    public string Export(string query) =>
        JsonSerializer.Serialize(_items.Where(m => m.Matches(query)), Options);

    public void Finish(Guid id, string? finalPath)
    {
        // A timer tick can already have observed after_move. Check the paths saved
        // with the markers, preserving split files that still exist.
        if (!_segments.Remove(id) || finalPath == null || !File.Exists(finalPath)) return;
        var stem = Path.ChangeExtension(finalPath, null);
        var replaced = _items.SelectMany(m => m.Points)
            .Where(p => p.JobId == id)
            .Select(p => p.OutputPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => string.Equals(Path.ChangeExtension(path, null), stem, StringComparison.OrdinalIgnoreCase)
                && !File.Exists(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (replaced.Count == 0) return;

        bool Matches(RecordingHighlightPoint point) => point.JobId == id && replaced.Contains(point.OutputPath);
        var updated = _items.Select(m => !m.Points.Any(Matches) ? m : m with
        {
            Points = m.Points.Select(p => Matches(p) ? p with { OutputPath = finalPath } : p).ToArray()
        }).ToArray();
        JsonFileStorage.Save(_file, updated, Options);
        for (var i = 0; i < updated.Length; i++)
            if (_items[i] != updated[i]) _items[i] = updated[i];
    }
}
