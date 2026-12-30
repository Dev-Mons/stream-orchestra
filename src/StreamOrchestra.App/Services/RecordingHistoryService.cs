using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal sealed class RecordingHistoryService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter<RecordingHistoryStatus>() }
    };

    private readonly string _path;
    private readonly ObservableCollection<RecordingHistoryEntry> _items;
    public ReadOnlyObservableCollection<RecordingHistoryEntry> Items { get; }
    public event Action<string>? SaveFailed;
    public event Action? SaveSucceeded;

    internal RecordingHighlightService Highlights { get; }

    public RecordingHistoryService(string dataFolder, TimeProvider? clock = null)
    {
        Highlights = new(dataFolder, clock ?? TimeProvider.System);
        _path = Path.Combine(dataFolder, "recording-history.json");
        _items = new(JsonFileStorage.LoadList<RecordingHistoryEntry>(_path, Options));
        Items = new(_items);
    }

    public void DetectInterruptions()
    {
        var changed = false;
        for (var i = 0; i < _items.Count; i++)
        {
            if (!_items[i].IsActive) continue;
            // The actual end time is unknown after a crash.
            _items[i] = Inspect(_items[i] with { InterruptionDetectedAt = DateTimeOffset.Now });
            changed = true;
        }
        if (changed) Save();
    }

    public Guid Begin(RecordingSessionViewModel session)
    {
        var request = session.Request;
        var id = Guid.NewGuid();
        _items.Insert(0, new(id, session.CatalogId, session.StreamUrl, session.DisplayName,
            session.DetailTitle, request.QualityId, Path.GetFullPath(request.OutputFolder), request.StartedAt));
        Save();
        return id;
    }

    public void Update(Guid id, string? path, long bytes, bool finalizing)
    {
        if (!finalizing) Highlights.Observe(id, path, bytes);
        var entry = _items.First(e => e.Id == id);
        var status = finalizing ? RecordingHistoryStatus.Finalizing : RecordingHistoryStatus.Recording;
        if (entry.OutputPath == path && entry.Status == status && (entry.Bytes.HasValue || bytes < 0))
        {
            // Refresh the live size without flushing the entire history on every timer tick.
            if (bytes >= 0 && entry.Bytes != bytes)
                _items[_items.IndexOf(entry)] = entry with { Bytes = bytes };
            return;
        }
        Replace(entry, entry with
        {
            Status = status, OutputPath = path, Bytes = bytes < 0 ? null : bytes,
            Message = finalizing ? "파일 정리 및 확인 중" : "녹화 진행 중"
        });
    }

    public void Finish(Guid id, RecordingResult result, DateTimeOffset end)
    {
        var entry = _items.First(e => e.Id == id);
        var status = result.OutputStatus switch
        {
            RecordingOutputStatus.Verified when result.Completion == RecordingCompletion.Stopped => RecordingHistoryStatus.Stopped,
            RecordingOutputStatus.Verified => RecordingHistoryStatus.Completed,
            RecordingOutputStatus.Partial => RecordingHistoryStatus.Partial,
            RecordingOutputStatus.Missing => RecordingHistoryStatus.Missing,
            RecordingOutputStatus.AuthenticationRequired or RecordingOutputStatus.Protected
                or RecordingOutputStatus.ExecutionFailed => RecordingHistoryStatus.Failed,
            _ when result.ExitCode == -1 => RecordingHistoryStatus.Failed,
            _ => RecordingHistoryStatus.NeedsVerification
        };
        var needsInspection = result.OutputPath is null || result.OutputStatus == RecordingOutputStatus.Missing;
        var finished = entry with
        {
            Status = status, Result = result, FinishedAt = end, Message = result.Message,
            OutputPath = result.OutputPath ?? entry.OutputPath, Bytes = needsInspection ? null : result.Bytes
        };
        if (needsInspection && result.OutputStatus != RecordingOutputStatus.Protected)
        {
            var found = Inspect(finished);
            if (found.Bytes.HasValue)
                finished = found with { Message = result.Message + " " + found.Message };
        }
        Replace(entry, finished);
        try { Highlights.Finish(id, result.OutputPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveFailed?.Invoke("하이라이트 최종 경로 갱신 실패 · " + ex.Message);
        }
    }

    private static RecordingHistoryEntry Inspect(RecordingHistoryEntry entry)
    {
        RecordingHistoryEntry Missing() => entry with
        {
            Status = RecordingHistoryStatus.Missing, Bytes = null, Message = "해당 작업의 파일이 없습니다. 저장 위치를 확인해 주세요."
        };
        try
        {
            // A crash can precede the first path report or leave a temporary container beside an empty target.
            var prefix = $"{entry.Id:N} ";
            if (!Path.IsPathFullyQualified(entry.OutputFolder)) throw new ArgumentException("저장 경로를 확인해 주세요.");
            var file = new DirectoryInfo(entry.OutputFolder).EnumerateFiles(prefix + "*")
                .Where(f => f.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && !f.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    && f.Extension is not (".ytdl" or ".json" or ".m3u8"))
                .OrderByDescending(f => f.Length > 0)
                .ThenByDescending(f => string.Equals(f.FullName, entry.OutputPath, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.Length)
                .FirstOrDefault();
            if (file is null) return Missing();
            return entry with
            {
                OutputPath = file.FullName, Bytes = file.Length,
                Status = file.Length > 0 ? RecordingHistoryStatus.Recoverable : RecordingHistoryStatus.NeedsVerification,
                Message = file.Length > 0 ? "파일이 남아 있습니다. 재검사로 영상과 재생 시간을 확인하세요." : "0바이트 파일을 보존했습니다."
            };
        }
        catch (DirectoryNotFoundException) { return Missing(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return entry with { Status = RecordingHistoryStatus.NeedsVerification, Bytes = null, Message = ex.Message };
        }
    }

    public async Task RecheckAsync(RecordingHistoryEntry entry, Func<string?> findProbe,
        CancellationToken cancellationToken = default)
    {
        if (!entry.CanRecheck || !_items.Contains(entry)) return;
        var checkedEntry = Inspect(entry);
        if (checkedEntry.Bytes > 0)
        {
            using var verifier = new SoopRecordingService { FindProbe = findProbe };
            var valid = await verifier.ProbeAsync(checkedEntry.OutputPath!);
            checkedEntry = valid switch
            {
                true => checkedEntry with { Status = RecordingHistoryStatus.Rechecked, Message = "영상 트랙과 재생 시간을 확인했습니다. 원본은 그대로 유지됩니다." },
                false => checkedEntry with { Status = RecordingHistoryStatus.Partial, Message = "영상 또는 재생 구간이 불완전합니다. 원본을 보존했습니다." },
                null => checkedEntry with { Status = RecordingHistoryStatus.NeedsVerification, Message = "ffprobe 도구와 검사 결과를 확인한 뒤 다시 시도하세요." }
            };
        }
        if (!cancellationToken.IsCancellationRequested && _items.Contains(entry)) Replace(entry, checkedEntry);
    }

    public void Remove(RecordingHistoryEntry entry)
    {
        if (!entry.IsActive && _items.Remove(entry)) Save();
    }

    private void Replace(RecordingHistoryEntry before, RecordingHistoryEntry after)
    {
        _items[_items.IndexOf(before)] = after;
        Save();
    }

    private void Save()
    {
        try { JsonFileStorage.Save(_path, _items, Options); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveFailed?.Invoke(ex.Message);
            return;
        }
        SaveSucceeded?.Invoke();
    }
}
