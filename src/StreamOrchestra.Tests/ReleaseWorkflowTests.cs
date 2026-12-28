namespace StreamOrchestra.Tests;

public sealed class ReleaseWorkflowTests
{
    [Fact]
    public void PullRequest_VerifiesSolutionBeforeOfflinePackaging()
    {
        var workflow = ReadWorkflow("ci.yml");

        Assert.Contains("on:\n  pull_request:\n\npermissions:\n  contents: read\n", workflow);
        Assert.DoesNotContain("write", workflow);
        Assert.DoesNotContain("secrets.", workflow);
        Assert.DoesNotContain("GITHUB_TOKEN", workflow);
        Assert.DoesNotContain("continue-on-error", workflow);
        Assert.DoesNotContain("if:", workflow);
        AssertInOrder(workflow,
            "dotnet restore StreamOrchestra.slnx",
            "dotnet build StreamOrchestra.slnx -c Release --no-restore",
            "dotnet test StreamOrchestra.slnx -c Release --no-build --nologo",
            "./scripts/release.ps1 -Version 0.0.1 -SkipTests -SkipUpload");
    }

    [Fact]
    public void Release_OnlyTagPushPublishesWithSharedScript()
    {
        var workflow = ReadWorkflow("release.yml");

        Assert.Contains("on:\n  push:\n    tags:\n      - 'v*'\n\npermissions:\n  contents: write\n", workflow);
        Assert.DoesNotContain("-SkipUpload", workflow, StringComparison.OrdinalIgnoreCase);
        AssertInOrder(workflow,
            "GITHUB_TOKEN: ${{ secrets.GITHUB_TOKEN }}",
            "$version = $env:GITHUB_REF_NAME.Substring(1)",
            "./scripts/release.ps1 -Version $version -RepositoryUrl \"$env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY\" -SkipTests");
    }

    [Theory]
    [InlineData("ci.yml")]
    [InlineData("release.yml")]
    public void WindowsWorkflows_UseFullHistoryAndSharedPackaging(string file)
    {
        var workflow = ReadWorkflow(file);

        AssertInOrder(workflow, "runs-on: windows-latest", "actions/checkout@",
            "fetch-depth: 0", "persist-credentials: false", "actions/setup-dotnet@",
            "global-json-file: global.json", "shell: pwsh", "./scripts/release.ps1");
        Assert.DoesNotContain("dotnet publish", workflow);
        Assert.DoesNotContain("vpk", workflow);
    }

    [Fact]
    public void SharedScript_ChecksExistingPackageBeforeTestingAndGuardsRemoteOperations()
    {
        var script = ReadFile("scripts", "release.ps1");

        AssertInOrder(script,
            "$upload = -not $SkipUpload -and -not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)",
            "if ($upload) {", "Get-GitHubRelease -Tag \"v$Version\"",
            "$existing.assets.name -ccontains \"StreamOrchestra-$Version-full.nupkg\"",
            "return", "if (-not $SkipTests)", "dotnet test", "dotnet tool restore", "dotnet publish",
            "-r win-x64", "--self-contained false", "-p:Version=$Version",
            "if ($upload) {", "dotnet vpk download github",
            "\"--packVersion\", $Version", "\"--noInst\"", "\"--runtime\", \"win-x64\"",
            "\"--framework\", \"net10.0-x64-desktop,webview2\"", "dotnet vpk @packArgs",
            "if ($upload) {", "dotnet vpk upload github", "--tag \"v$Version\"", "Set-GitHubReleaseBody");
    }

    [Fact]
    public void OfflineGeneratedNotesAreTemporaryEvenIfPackFails()
    {
        AssertInOrder(ReadFile("scripts", "release.ps1"), "$temporaryNotes = $null", "try {",
            "if (-not (Test-Path $ReleaseNotesPath))", "if ($SkipUpload)", "[IO.Path]::GetTempPath()",
            "$ReleaseNotesPath = $temporaryNotes", "New-ReleaseNotesFromCommits -Version",
            "dotnet vpk @packArgs", "finally {", "Remove-Item -LiteralPath $temporaryNotes");
    }

    private static void AssertInOrder(string text, params string[] fragments)
    {
        var offset = 0;
        foreach (var fragment in fragments)
        {
            var index = text.IndexOf(fragment, offset, StringComparison.Ordinal);
            Assert.True(index >= 0, $"Expected '{fragment}' after offset {offset}.");
            offset = index + fragment.Length;
        }
    }

    private static string ReadWorkflow(string file) => ReadFile(".github", "workflows", file);

    private static string ReadFile(params string[] parts) =>
        File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", .. parts]))
            .ReplaceLineEndings("\n");
}
