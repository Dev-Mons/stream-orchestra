using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StreamOrchestra.App.Views;

[JsonConverter(typeof(JsonStringEnumConverter<QualityState>))]
public enum QualityState
{
    Sending, Confirmed, AlreadyApplied, Unconfirmed, Unsupported, Deferred, Failed
}

public sealed record StreamQualityApplyResult(QualityState State, string Message)
{
    public bool IsSuccess => State is QualityState.Confirmed or QualityState.AlreadyApplied;
    public bool CanRetry => !IsSuccess && State != QualityState.Sending;
}

// One request at a time per WebView. A navigation also invalidates in-flight script replies.
internal sealed class QualityRequest
{
    private long generation;
    private Func<bool, Task<string>>? retryProbe;
    public StreamQualityApplyResult? Current { get; private set; }
    public event Action? Changed;

    public void Reset()
    {
        generation++;
        retryProbe = null;
        Current = null;
        Changed?.Invoke();
    }

    public Task RetryAsync(StreamQualityApplyResult expected) =>
        expected.CanRetry && ReferenceEquals(Current, expected) && retryProbe != null
            ? ApplyAsync(retryProbe) : Task.CompletedTask;

    public async Task ApplyAsync(Func<bool, Task<string>> probe, int timeoutMs = 8000)
    {
        var id = ++generation;
        retryProbe = probe;
        var clock = Stopwatch.StartNew();
        var sent = false;
        var result = new StreamQualityApplyResult(QualityState.Sending, "화질 확인 중");
        Current = result;
        Changed?.Invoke();
        try
        {
            while (id == generation && clock.ElapsedMilliseconds < timeoutMs)
            {
                var remaining = Math.Max(1, timeoutMs - (int)clock.ElapsedMilliseconds);
                var json = await probe(!sent).WaitAsync(TimeSpan.FromMilliseconds(remaining));
                if (id != generation) return;
                result = JsonSerializer.Deserialize<StreamQualityApplyResult>(json)
                    ?? throw new InvalidOperationException("플레이어 응답 없음");
                if (result.State == QualityState.Sending)
                {
                    sent = true;
                    Current = result;
                    Changed?.Invoke();
                }
                if (result.IsSuccess || result.State == QualityState.Failed) break;
                await Task.Delay(Math.Clamp(timeoutMs - (int)clock.ElapsedMilliseconds, 1, 250));
            }
        }
        catch (TimeoutException)
        {
            result = new(QualityState.Unconfirmed, "적용 미확인 · 응답 시간 초과");
        }
        catch (Exception ex)
        {
            result = new(QualityState.Failed, $"실패 · {ex.Message}");
        }
        if (id != generation) return;
        Current = result.State == QualityState.Sending
            ? new(QualityState.Unconfirmed, "적용 미확인 · 선택 표시 없음")
            : result;
        Changed?.Invoke();
    }
}
