using System.IO;
using System.Net;
using System.Net.Http;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal static class RecordingFailurePolicy
{
    public static RecordingFailure Classify(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
            => RecordingFailure.Authentication,
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout } => RecordingFailure.Transient,
        HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError
            or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded or HttpRequestError.Unknown }
            => RecordingFailure.Transient,
        TimeoutException or OperationCanceledException => RecordingFailure.Transient,
        UnauthorizedAccessException => RecordingFailure.Permission,
        IOException io when (io.HResult & 0xffff) is 39 or 112 => RecordingFailure.DiskFull,
        _ => RecordingFailure.Unknown
    };

    // A bare HTTP 403 or a broadcast password prompt doesn't establish that an account is needed.
    public static bool RequestsAccount(string line) =>
        line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase) &&
        (line.Contains("--username", StringComparison.OrdinalIgnoreCase) ||
         line.Contains("subscribers only", StringComparison.OrdinalIgnoreCase) ||
         line.Contains("login required", StringComparison.OrdinalIgnoreCase));

    public static string? LoginError(string line)
    {
        if (!line.Contains("Unable to login:", StringComparison.OrdinalIgnoreCase)) return null;
        if (line.Contains("second_login.php", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("user_security.php", StringComparison.OrdinalIgnoreCase))
            return "SOOP에서 추가 인증을 요청했어요. 녹화 창에서는 추가 인증을 진행할 수 없습니다. SOOP에서 계정 상태를 확인해 주세요.";
        if (line.Contains("wrong password", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("username/password incorrectly", StringComparison.OrdinalIgnoreCase))
            return "SOOP에서 ID 또는 비밀번호를 확인하지 못했어요. 소셜 로그인 계정과 SOOP 계정을 구분해 주세요.";
        return "SOOP 로그인에 실패했어요. SOOP에서 계정 상태와 로그인 방식을 확인해 주세요.";
    }

    // Retain only a category, never downloader diagnostics or supplied credentials in history.
    public static RecordingFailure FromDiagnostic(string line)
    {
        bool Has(params ReadOnlySpan<string> terms)
        {
            foreach (var term in terms)
                if (line.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        if (Has("no space left", "disk full", "disk is full", "not enough space on the disk",
                "errno 28", "winerror 112", "공간이 부족")) return RecordingFailure.DiskFull;
        if (Has("permission denied", "access is denied", "winerror 5", "액세스가 거부"))
            return RecordingFailure.Permission;
        if (line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase) &&
            Has("DRM protected", "DRM-protected", "protected by DRM"))
            return RecordingFailure.Protected;
        if (Has("401 unauthorized", "403 forbidden", "http error 401", "http error 403",
                "login", "log in", "sign in", "--username", "password", "subscriber", "members-only",
                "authentication", "private broadcast", "로그인", "비밀번호", "구독자", "인증"))
            return RecordingFailure.Authentication;
        if (Has("is not live", "not currently live", "stream has ended", "broadcast has ended",
                "livestream ended", "offline", "방송이 종료")) return RecordingFailure.Ended;
        if (Has("timed out", "timeout", "connection reset", "connection refused", "connection aborted",
                "remote end closed", "network is unreachable", "temporary failure", "incomplete read",
                "winerror 10053", "winerror 10054", "winerror 10060", "winerror 10061", "getaddrinfo failed",
                "http error 408", "http error 429", "http error 500", "http error 502",
                "http error 503", "http error 504")) return RecordingFailure.Transient;
        return RecordingFailure.Unknown;
    }
}
