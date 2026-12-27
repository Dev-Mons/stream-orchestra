using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class UpdateRestartNoticeTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    private readonly UpdateRestartNotice _notice = new();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void OnlyUpdateRestartShowsInstalledNotesAndOnlyOnce()
    {
        WriteManifest("## 개선 사항\n- **재생** 오류 수정");

        Assert.Null(_notice.TakeMessage(_directory));
        _notice.MarkRestarted("1.2.3");

        Assert.Equal("StreamOrchestra 1.2.3 버전으로 업데이트했습니다.\n\n변경 내역\n개선 사항\n• 재생 오류 수정",
            _notice.TakeMessage(_directory));
        Assert.Null(_notice.TakeMessage(_directory));
        Assert.Null(new UpdateRestartNotice().TakeMessage(_directory));
    }

    [Fact]
    public void ScrollableNoticeKeepsAllLines()
    {
        WriteManifest(string.Join("\n", Enumerable.Range(1, 30).Select(i => $"- 항목 {i}")));
        _notice.MarkRestarted("1.2.3");

        Assert.EndsWith("• 항목 30", _notice.TakeMessage(_directory));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid xml")]
    [InlineData("<package><metadata><id>StreamOrchestra</id><version>1.2.3</version></metadata></package>")]
    public void MissingOrUnreadableNotesStillConfirmVersion(string? manifest)
    {
        if (manifest is not null) File.WriteAllText(Path.Combine(_directory, "sq.version"), manifest);
        _notice.MarkRestarted("1.2.3");

        Assert.Equal("StreamOrchestra 1.2.3 버전으로 업데이트했습니다.", _notice.TakeMessage(_directory));
        Assert.Null(_notice.TakeMessage(_directory));
    }

    [Fact]
    public void DoesNotShowNotesFromAnotherVersion()
    {
        WriteManifest("다른 버전의 내역");
        _notice.MarkRestarted("1.2.4");

        Assert.Equal("StreamOrchestra 1.2.4 버전으로 업데이트했습니다.", _notice.TakeMessage(_directory));
    }

    private void WriteManifest(string notes) =>
        File.WriteAllText(Path.Combine(_directory, "sq.version"), $"""
            <package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
              <metadata>
                <id>StreamOrchestra</id>
                <version>1.2.3</version>
                <releaseNotes><![CDATA[{notes}]]></releaseNotes>
              </metadata>
            </package>
            """);
}
