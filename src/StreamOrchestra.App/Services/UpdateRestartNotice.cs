using System.IO;
using Velopack.NuGet;

namespace StreamOrchestra.App.Services;

internal sealed class UpdateRestartNotice
{
    private string? _updatedVersion;

    public void MarkRestarted(string version) => _updatedVersion = version;

    public string? TakeMessage(string appDirectory)
    {
        if (_updatedVersion is not { } version) return null;
        _updatedVersion = null;

        // 설치된 패키지에 포함된 내역만 사용한다. 재시작 후에는 최신 배포 버전이 달라질 수 있다.
        var message = $"StreamOrchestra {version} 버전으로 업데이트했습니다.";
        if (PackageManifest.TryParseFromFile(Path.Combine(appDirectory, "sq.version"), out var manifest) &&
            manifest.Version?.ToString() == version &&
            ReleaseNotesFormatter.ToPlainText(manifest.ReleaseNotes, maxLines: int.MaxValue) is { } notes)
        {
            message += $"\n\n변경 내역\n{notes}";
        }

        return message;
    }
}
