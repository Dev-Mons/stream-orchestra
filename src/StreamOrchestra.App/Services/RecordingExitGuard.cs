using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

// Shared by the recording window, its owner and the updater on the UI dispatcher.
internal sealed class RecordingExitGuard
{
    public bool Busy { get; private set; }
    internal TimeSpan DelayWarning { get; init; } = TimeSpan.FromSeconds(6);

    public async Task<bool> PrepareAsync(int count, Func<int, bool> confirm,
        Func<Task<RecordingResult[]>> stopAll, Action<string> notify)
    {
        if (Busy) return false;
        Busy = true;
        var accepted = false;
        try
        {
            if (count == 0)
            {
                accepted = true;
                return true;
            }
            if (!confirm(count)) return false;

            var cleanup = stopAll();
            if (await Task.WhenAny(cleanup, Task.Delay(DelayWarning)) != cleanup)
                notify("녹화 정리가 지연되고 있습니다. 파일 확인이 끝날 때까지 기다립니다.");
            var results = await cleanup;
            var warnings = results.Where(r => r.OutputStatus != RecordingOutputStatus.Verified)
                .Select(r => r.OutputPath is null ? r.Message : $"{r.Message} ({r.OutputPath})").ToArray();
            if (warnings.Length > 0) notify(string.Join(Environment.NewLine, warnings));
            accepted = true;
            return true;
        }
        catch (Exception ex)
        {
            notify($"녹화 정리를 확인하지 못해 종료를 취소했습니다. {ex.Message}");
            return false;
        }
        finally
        {
            if (!accepted) Busy = false;
        }
    }

    public void Release() => Busy = false;
}
