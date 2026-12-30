using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

public sealed class SoopRecordingService : IDisposable
{
    private readonly object _sync = new();
    private Process? _process;
    private TaskCompletionSource? _stop;
    private volatile string? _outputPath;
    internal TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(8);
    internal Func<string?> FindProbe { get; init; } = new RecordingToolService().FindFfprobeExecutable;
    public string? OutputPath => _outputPath;
    internal event Action? FinalizingOutput;

    public long OutputBytes
    {
        get
        {
            if (_outputPath is not { } path) return -1;
            try { return new FileInfo(path).Length; }
            catch (FileNotFoundException) { return -1; }
            catch (DirectoryNotFoundException) { return -1; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -2; }
        }
    }

    public bool IsRecording
    {
        get
        {
            lock (_sync)
            {
                if (_process is null)
                {
                    return false;
                }

                try
                {
                    return !_process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }
    }

    public static bool IsSupportedSoopUrl(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        var host = uri.Host;
        return IsHostOrSubdomain(host, "sooplive.com") ||
               IsHostOrSubdomain(host, "sooplive.co.kr") ||
               IsHostOrSubdomain(host, "afreecatv.com");
    }

    public static IReadOnlyList<string> BuildArguments(
        RecordingRequest request,
        string? ffmpegExecutablePath = null)
    {
        var format = request.QualityId switch
        {
            "1080" => "b[height<=1080]/b",
            "720" => "b[height<=720]/b",
            "540" => "b[height<=540]/b",
            "360" => "b[height<=360]/b",
            _ => "b"
        };
        var timestamp = request.StartedAt.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var hasUsername = !string.IsNullOrWhiteSpace(request.Username);
        var hasPassword = !string.IsNullOrEmpty(request.Password);
        if (hasUsername != hasPassword)
        {
            throw new ArgumentException("SOOP ID와 비밀번호를 모두 입력해 주세요.", nameof(request));
        }

        List<string> arguments =
        [
            "--ignore-config",
            "--no-playlist",
            "--newline",
            "--progress",
            "--no-part",
            "--hls-use-mpegts",
            "--windows-filenames",
            "--trim-filenames", "180"
        ];
        if (request.Scheduled)
        {
            // The scheduler owns the retry budget, including extractor and fragment failures.
            arguments.AddRange(["--retries", "0", "--fragment-retries", "0",
                "--extractor-retries", "0", "--file-access-retries", "0",
                "--abort-on-unavailable-fragments"]);
        }
        if (hasUsername)
        {
            arguments.Add("--username");
            arguments.Add(request.Username!.Trim());
            arguments.Add("--password");
            arguments.Add(request.Password!);
        }
        if (!string.IsNullOrWhiteSpace(ffmpegExecutablePath))
        {
            arguments.Add("--ffmpeg-location");
            arguments.Add(ffmpegExecutablePath);
        }

        arguments.AddRange(
        [
            "--format", format,
            "--paths", request.OutputFolder,
            "--output", $"%(title).100B [%(id)s] {timestamp}.%(ext)s",
            request.StreamUrl
        ]);
        return arguments;
    }

    public Task<RecordingResult> RecordAsync(
        string executablePath,
        string ffmpegExecutablePath,
        RecordingRequest request,
        IProgress<string>? output = null,
        CancellationToken cancellationToken = default) =>
        RecordJobAsync(Guid.NewGuid(), executablePath, ffmpegExecutablePath, request, output, cancellationToken);

    internal async Task<RecordingResult> RecordJobAsync(
        Guid jobId, string executablePath, string ffmpegExecutablePath, RecordingRequest request,
        IProgress<string>? output, CancellationToken cancellationToken, Uri? explorerMedia = null)
    {
        if (explorerMedia == null && !File.Exists(executablePath))
        {
            throw new FileNotFoundException("녹화 도구를 찾을 수 없습니다.", executablePath);
        }
        if (!File.Exists(ffmpegExecutablePath))
        {
            throw new FileNotFoundException("라이브 방송 저장에 필요한 FFmpeg를 찾을 수 없습니다.", ffmpegExecutablePath);
        }

        if (!IsSupportedSoopUrl(request.StreamUrl))
        {
            throw new ArgumentException("SOOP 방송 주소를 입력해 주세요.", nameof(request));
        }

        var folder = Directory.CreateDirectory(request.OutputFolder).FullName;
        var job = jobId.ToString("N");
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = folder
        };
        List<string> arguments;
        string? directPath = null;
        if (explorerMedia == null)
        {
            arguments = BuildArguments(request with { OutputFolder = folder }, ffmpegExecutablePath).ToList();
            var template = arguments.LastIndexOf("--output") + 1;
            arguments[template] = $"{job} {arguments[template]}";
            arguments.InsertRange(0, ["--encoding", "utf-8", "--no-simulate", "--no-quiet",
                "--progress-template", "download:SO_PATH:%(progress.filename)s",
                "--print", "before_dl:SO_PATH:%(filename)s", "--print", "after_move:SO_PATH:%(filepath)s"]);
        }
        else
        {
            if (!ExplorerLiveStream.IsMediaUri(explorerMedia) || SoopChannel.Id(request.StreamUrl) is not { } channel)
                throw new InvalidDataException("SOOP 영상 주소를 확인할 수 없습니다.");
            directPath = Path.Combine(folder, $"{job} {channel} {request.StartedAt:yyyyMMdd_HHmmss}.ts");
            startInfo.FileName = ffmpegExecutablePath;
            arguments = ["-nostats", "-hide_banner", "-loglevel", "error", "-n", "-stdin",
                "-protocol_whitelist", "https,tls,tcp,crypto", "-rw_timeout", "15000000",
                "-referer", "https://play.sooplive.com/", "-i", explorerMedia.AbsoluteUri,
                "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-f", "mpegts", directPath];
        }
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        // WaitForExitAsync can include redirected streams held open by descendants.
        // Observe process exit independently so the EOF deadline starts at exit.
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { } line)
            {
                stdout.TrySetResult();
                return;
            }
            if (directPath != null) return;
            if (TryReadOutputPath(line, folder, job) is { } path)
            {
                lock (_sync)
                {
                    if (_process == process && !stdout.Task.IsCompleted) _outputPath = path;
                }
            }
            else
                ReportLine(output, line);
        };
        var failure = RecordingFailure.Unknown;
        var accountRequested = false;
        string? loginError = null;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) stderr.TrySetResult();
            else
            {
                var category = RecordingFailurePolicy.FromDiagnostic(e.Data);
                if (category > failure) failure = category;
                accountRequested |= RecordingFailurePolicy.RequestsAccount(e.Data);
                loginError ??= RecordingFailurePolicy.LoginError(e.Data);
                // Signed media links may appear in FFmpeg diagnostics.
                if (directPath == null) ReportLine(output, e.Data);
            }
        };

        lock (_sync)
        {
            if (_process is not null)
            {
                process.Dispose();
                throw new InvalidOperationException("이미 녹화가 진행 중입니다.");
            }

            _process = process;
            _stop = stop;
            _outputPath = directPath;
        }

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("녹화 프로세스를 시작하지 못했습니다.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var registration = cancellationToken.Register(Stop);
            var exit = exited.Task;
            var requested = await Task.WhenAny(exit, stop.Task) == stop.Task;
            var forced = false;
            if (requested && !process.HasExited)
            {
                // FFmpeg accepts q on stdin when the downloader passes the pipe through.
                try
                {
                    process.StandardInput.WriteLine("q");
                    process.StandardInput.Close();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { }

                try { await exit.WaitAsync(StopTimeout); }
                catch (TimeoutException)
                {
                    forced = true;
                    KillTree(process);
                }
            }
            await exit;
            try { await Task.WhenAll(stdout.Task, stderr.Task).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException)
            {
                // Freeze the last reported path before verification.
                lock (_sync) stdout.TrySetCanceled();
            }
            FinalizingOutput?.Invoke();
            var result = await VerifyAsync(process.ExitCode, requested, forced);
            if (requested || cancellationToken.IsCancellationRequested || process.ExitCode == 0)
                return result;

            if (failure == RecordingFailure.Protected && result.Bytes == 0)
                return RecordingResult.ProtectedBroadcast(process.ExitCode);
            if (directPath != null && result.Bytes == 0 && failure == RecordingFailure.Authentication)
                return ExplorerLoginRequired(process.ExitCode);
            if (directPath != null && result.OutputStatus == RecordingOutputStatus.Missing &&
                (failure == RecordingFailure.Transient || process.ExitCode == -138))
                return result with
                {
                    Failure = RecordingFailure.Transient,
                    OutputStatus = RecordingOutputStatus.ExecutionFailed,
                    Message = "영상 서버와의 연결이 끊겼거나 응답 시간이 초과됐습니다. 잠시 후 다시 시도하세요."
                };
            if (failure == RecordingFailure.Authentication && result.OutputPath is null &&
                (accountRequested || !string.IsNullOrWhiteSpace(request.Username)))
            {
                // SOOP can return the same login error for age and subscription restrictions.
                return result with
                {
                    Failure = failure,
                    OutputStatus = RecordingOutputStatus.AuthenticationRequired,
                    Message = loginError ?? (string.IsNullOrWhiteSpace(request.Username)
                        ? "성인 인증이나 구독이 필요한 방송일 수 있어요. 이 방송을 볼 수 있는 SOOP 계정으로 로그인해 주세요."
                        : "SOOP에서 방송 접근을 허용하지 않았어요. 해당 계정의 성인 인증과 구독 등 시청 권한을 확인해 주세요.")
                };
            }
            return result with { Failure = failure };
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    _stop = null;
                }
            }

            process.Dispose();
        }
    }

    internal static RecordingResult ExplorerLoginRequired(int code) =>
        new(RecordingCompletion.Failed, code,
            "왼쪽 SOOP 탐색에서 로그인한 뒤 이 방송을 시청할 수 있는지 확인하고 다시 시도하세요.")
        {
            Failure = RecordingFailure.Authentication, OutputStatus = RecordingOutputStatus.AuthenticationRequired
        };

    private static void KillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // A child may have exited or denied access. Still wait for the root before inspecting its file.
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception retry) when (retry is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    public void Stop()
    {
        lock (_sync) _stop?.TrySetResult();
    }

    private static string? TryReadOutputPath(string line, string folder, string job)
    {
        const string marker = "SO_PATH:";
        const string destination = "[download] Destination: ";
        var value = line.StartsWith(marker, StringComparison.Ordinal) ? line[marker.Length..].Trim()
            : line.StartsWith(destination, StringComparison.Ordinal) ? line[destination.Length..].Trim()
            : null;
        if (value is null || !Path.GetFileName(value).StartsWith(job + " ", StringComparison.Ordinal))
            return null;

        try
        {
            var path = Path.GetFullPath(value, folder);
            return string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(folder),
                StringComparison.OrdinalIgnoreCase) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<RecordingResult> VerifyAsync(int code, bool stopped, bool forced)
    {
        var path = OutputPath;
        var bytes = OutputBytes;
        RecordingResult Result(RecordingOutputStatus status, string message) =>
            new(status == RecordingOutputStatus.Verified
                ? stopped ? RecordingCompletion.Stopped : RecordingCompletion.Completed
                : RecordingCompletion.Failed, code,
                (forced ? "정리 시간 초과로 강제 종료했습니다. " : "") + message)
            {
                OutputStatus = status, OutputPath = path, Bytes = Math.Max(0, bytes), Forced = forced
            };

        if (path is null) return Result(RecordingOutputStatus.Unverified, "출력 경로를 확인할 수 없습니다.");
        if (bytes == -1) return Result(RecordingOutputStatus.Missing, "출력 파일을 찾지 못했습니다.");
        if (bytes == -2) return Result(RecordingOutputStatus.Unverified, "파일 크기를 확인할 수 없습니다.");
        if (bytes == 0) return Result(RecordingOutputStatus.Empty, "출력 파일이 0바이트입니다.");
        if (forced || code != 0) return Result(RecordingOutputStatus.Partial, $"부분 저장 · 도구 종료 코드 {code}");

        var verified = await ProbeAsync(path);
        return verified switch
        {
            true => Result(RecordingOutputStatus.Verified, stopped ? "중지한 지점까지 저장을 확인했습니다." : "녹화 파일을 확인했습니다."),
            false => Result(RecordingOutputStatus.Partial, "부분 저장 · 영상 트랙 또는 재생 구간이 불완전합니다."),
            null => Result(RecordingOutputStatus.Unverified, "검증 전 · ffprobe 또는 검사 결과를 확인해 주세요.")
        };
    }

    internal async Task<bool?> ProbeAsync(string path)
    {
        try
        {
            if (FindProbe() is not { } probe) return null;
            using var process = Process.Start(new ProcessStartInfo(probe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-v", "error", "-show_entries", "stream=codec_type:format=duration",
                    "-of", "json", path }
            });
            if (process is null) return null;
            var json = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                KillTree(process);
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (TimeoutException) { }
                return null;
            }
            if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(await errors)) return false;
            using var document = JsonDocument.Parse(await json);
            var root = document.RootElement;
            if (!root.TryGetProperty("streams", out var streams)) return null;
            if (!streams.EnumerateArray().Any(s => s.TryGetProperty("codec_type", out var type)
                && type.GetString() == "video")) return false;
            if (!root.TryGetProperty("format", out var format) ||
                !format.TryGetProperty("duration", out var duration) ||
                !double.TryParse(duration.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || !double.IsFinite(seconds)) return null;
            return seconds > 0;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        Stop();
    }

    private static bool IsHostOrSubdomain(string host, string expectedHost) =>
        host.Equals(expectedHost, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith('.' + expectedHost, StringComparison.OrdinalIgnoreCase);

    private static void ReportLine(IProgress<string>? progress, string? line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            progress?.Report(line);
        }
    }
}
