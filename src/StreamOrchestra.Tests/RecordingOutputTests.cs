using System.Diagnostics;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

[Collection(nameof(WindowChromeCollection))]
public sealed class RecordingOutputTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private string Tool => Path.Combine(folder, "fake.exe");

    public RecordingOutputTests()
    {
        try { CompileTool(); }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CompileTool()
    {
        var source = Path.Combine(folder, "fake.cs");
        File.WriteAllText(source, """
            using System;
            using System.IO;
            using System.Threading;
            class Tool {
                static int Main(string[] args) {
                    if (args[0] == "-nostats") return -138;
                    var mode = Path.GetFileName(args[args.Length - 1]);
                    if (args[0] == "-v") {
                        mode = mode.Substring(mode.IndexOf(' ') + 1);
                        if (mode.StartsWith("invalid")) return 1;
                        if (mode.StartsWith("notrack")) {
                            Console.WriteLine("{\"streams\":[]}");
                            return 0;
                        }
                        if (mode.StartsWith("short")) {
                            Console.WriteLine("{\"streams\":[{\"codec_type\":\"video\"}],\"format\":{\"duration\":\"0\"}}");
                            return 0;
                        }
                        Console.WriteLine(mode.StartsWith("unknown") ? "{}" :
                            "{\"streams\":[{\"codec_type\":\"video\"}],\"format\":{\"duration\":\"2.5\"}}");
                        return 0;
                    }
                    if (mode == "public" && (Array.IndexOf(args, "--username") >= 0 || Array.IndexOf(args, "--password") >= 0))
                        return 2;
                    if (mode == "second-login") {
                        Console.Error.WriteLine("ERROR: [soop:live] Unable to login: soop:live said: https://login.sooplive.com/afreeca/second_login.php");
                        return 1;
                    }
                    if (mode == "restricted" && Array.IndexOf(args, "--username") < 0) {
                        Console.Error.WriteLine("ERROR: [soop:live] sample: This livestream is for subscribers only. Use --username and --password, --netrc-cmd, or --netrc (afreecatv) to provide account credentials");
                        return 1;
                    }
                    if (mode == "forbidden") {
                        Console.Error.WriteLine("ERROR: HTTP Error 403: Forbidden");
                        return 1;
                    }
                    var template = args[Array.IndexOf(args, "--output") + 1];
                    var path = template.Split(' ')[0] + " " + mode + ".mp4";
                    Console.WriteLine(mode == "normal" ? "SO_PATH:" + path : "[download] Destination: " + path);
                    Console.WriteLine("SO_PATH:other.mp4");
                    if (mode == "missing") return 0;
                    File.WriteAllBytes(path, new byte[0]);
                    if (mode == "zero") return 0;
                    if (mode == "stop") Thread.Sleep(500);
                    File.WriteAllBytes(path, new byte[100]);
                    if (mode == "move") {
                        var final = Path.ChangeExtension(path, ".mkv");
                        File.Move(path, final);
                        Console.Error.Write("finalizing");
                        Console.Write("SO_PATH:" + final);
                        return 0;
                    }
                    if (mode == "stop") return Console.ReadLine() == "q" ? 0 : 1;
                    if (mode == "force") Thread.Sleep(30000);
                    return mode == "error" ? 1 : 0;
                }
            }
            """);
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using var process = Process.Start(new ProcessStartInfo(compiler)
        {
            ArgumentList = { "/nologo", "/out:" + Tool, source },
            CreateNoWindow = true
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private RecordingRequest Request(string mode) =>
        new("https://play.sooplive.com/" + mode, folder, "best", DateTimeOffset.Now);

    [Theory]
    [InlineData("zero", "0바이트")]
    [InlineData("missing", "파일 없음")]
    public Task CancelWindowCloseKeepsOtherRecordingAndFlagsBadOutput(string mode, string label) =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var prompts = 0;
            var window = new App.Views.RecordingWindow(null, new RecordingCatalogStorageService(folder),
                folder, count => { prompts += count; return false; },
                new RecordingToolService(toolsFolder: folder)) { ShowInTaskbar = false, Opacity = 0 };
            using var active = new RecordingSessionViewModel("active", Request("stop")) { ProbeResolver = () => Tool };
            using var bad = new RecordingSessionViewModel("bad", Request(mode)) { ProbeResolver = () => Tool };
            RecordingSummary summary = default;
            window.SummaryChanged += (value, _) => summary = value;
            var task = active.StartAsync(Tool, Tool, folder);
            Task? failure = null;
            try
            {
                TestWindowHost.ShowHidden(window);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.Track(active, task);
                var output = bad.StartAsync(Tool, Tool, folder);
                failure = output;
                window.Track(bad, output);
                Assert.Equal(RecordingCompletion.Failed, (await output).Completion);
                Assert.Equal(label, bad.StateLabel);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (active.State != RecordingSessionState.Recording)
                {
                    await Task.Delay(30, timeout.Token);
                    active.Tick(DateTimeOffset.Now);
                }
                Assert.Equal(new RecordingSummary(0, 1, 0, 1), summary);
                Assert.Contains("실패/확인 필요 1", window.SystemStatusTextBlock.Text);
                window.ProblemsButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert.Same(bad, window.RecordingListBox.SelectedItem);
                window.Close();
                Assert.Equal(1, prompts);
                Assert.True(window.IsVisible);
                Assert.False(window.ExitPending);
                Assert.True(window.HasActiveRecordings);
                Assert.False(task.IsCompleted);
                Assert.Equal(RecordingSessionState.Recording, active.State);
            }
            finally
            {
                active.RequestStop();
                bad.RequestStop();
                await Task.WhenAll(task, failure ?? Task.CompletedTask);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if (window.IsVisible) window.Close();
            }
        });

    [Fact]
    public async Task ImmediateExitDrainsAfterMovePathWithoutTrailingNewline()
    {
        using var service = new SoopRecordingService { FindProbe = () => Tool };
        var result = await service.RecordAsync(Tool, Tool, Request("move"));
        Assert.EndsWith(" move.mkv", result.OutputPath);
        Assert.Equal(RecordingOutputStatus.Verified, result.OutputStatus);
        Assert.Equal(100, result.Bytes);
    }

    [Fact]
    public async Task RestrictedLiveOffersLoginOnSameEntryAndCanRetry()
    {
        using var session = new RecordingSessionViewModel("job", Request("restricted"))
            { History = new RecordingHistoryService(folder), ProbeResolver = () => Tool };
        var failed = await session.StartAsync(Tool, Tool, folder);
        Assert.Equal(RecordingFailure.Authentication, failed.Failure);
        Assert.Equal("인증 필요", session.StateLabel);
        Assert.True(session.RequiresCredentials);
        Assert.Equal("인증 후 녹화", session.PrimaryActionLabel);
        Assert.Contains("성인 인증", session.Activities[0].Message);
        var entry = Assert.Single(new RecordingHistoryService(folder).Items);
        Assert.Equal(RecordingHistoryStatus.Failed, entry.Status);
        Assert.Equal(session.Activities[0].Message, entry.Message);
        using var restored = RecordingSessionViewModel.FromCatalogItem(session.ToCatalogItem(), folder);
        Assert.True(restored.RequiresCredentials);
        Assert.Equal("인증 후 녹화", restored.PrimaryActionLabel);

        var retry = await session.StartAsync(Tool, Tool, folder, "viewer", "temporary");
        Assert.Equal(RecordingCompletion.Completed, retry.Completion);
        Assert.Equal("완료", session.StateLabel);
        Assert.Null(session.Request.Password);
    }

    [Fact]
    public async Task PublicRetryDoesNotSendSavedIdAndClearsLoginRequirement()
    {
        using var session = new RecordingSessionViewModel("job", Request("public") with { Username = "viewer" },
            requiresCredentials: true) { ProbeResolver = () => Tool };
        var result = await session.StartAsync(Tool, Tool, folder);
        Assert.Equal(RecordingCompletion.Completed, result.Completion);
        Assert.False(session.ToCatalogItem().RequiresCredentials);
        Assert.Null(session.ToCatalogItem().Username);
        Assert.Equal("녹화 시작", session.PrimaryActionLabel);
    }

    [Fact]
    public async Task SecondLoginIsDistinguishedFromARestrictedBroadcast()
    {
        using var session = new RecordingSessionViewModel("job", Request("second-login"),
            requiresCredentials: true);
        var result = await session.StartAsync(Tool, Tool, folder, "viewer", "temporary");
        Assert.Equal(RecordingOutputStatus.AuthenticationRequired, result.OutputStatus);
        Assert.Contains("추가 인증", result.Message);
        Assert.DoesNotContain("https://", result.Message);
    }

    [Fact]
    public async Task ExplorerMediaTimeoutDoesNotReportMissingFile()
    {
        using var session = new RecordingSessionViewModel("job", Request("timeout"));
        var result = await session.StartAsync(Tool, Tool, folder, explorer: (_, _) =>
            Task.FromResult(new Uri("https://stream.sooplive.com/sample.m3u8")));
        Assert.Equal(RecordingFailure.Transient, result.Failure);
        Assert.Equal(RecordingOutputStatus.ExecutionFailed, result.OutputStatus);
        Assert.Contains("시간이 초과", result.Message);
        Assert.DoesNotContain("파일 없음", session.StateLabel);
    }

    [Fact]
    public async Task GenericForbiddenDoesNotMakeManualRecordingRequireAnAccount()
    {
        using var session = new RecordingSessionViewModel("job", Request("forbidden"));
        await session.StartAsync(Tool, Tool, folder);
        Assert.False(session.RequiresCredentials);
        Assert.Equal("녹화 시작", session.PrimaryActionLabel);
    }

    [Fact]
    public async Task MissingToolIsAnExecutionFailureWithoutFileSize()
    {
        using var session = new RecordingSessionViewModel("job", Request("normal"))
            { History = new RecordingHistoryService(folder) };
        var result = await session.StartAsync(Path.Combine(folder, "missing.exe"), Tool, folder);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("확인 필요", session.StateLabel);
        var entry = Assert.Single(new RecordingHistoryService(folder).Items);
        Assert.Equal(RecordingHistoryStatus.Failed, entry.Status);
        Assert.Null(entry.Bytes);
        Assert.DoesNotContain("0 B", entry.FileLabel);
    }

    [Theory]
    [InlineData("missing", null)]
    [InlineData("zero", 0L)]
    public async Task HistoryDistinguishesMissingAndEmptyFiles(string mode, long? expected)
    {
        using var session = new RecordingSessionViewModel("job", Request(mode))
            { History = new RecordingHistoryService(folder) };
        await session.StartAsync(Tool, Tool, folder);
        var entry = Assert.Single(new RecordingHistoryService(folder).Items);
        Assert.Equal(expected, entry.Bytes);
        if (expected is null)
        {
            Assert.Equal(RecordingHistoryStatus.Missing, entry.Status);
            Assert.DoesNotContain("0 B", entry.FileLabel);
        }
        else Assert.StartsWith("0 B · ", entry.FileLabel);
    }

    [Fact]
    public async Task MissingOutputCannotComplete()
    {
        using var service = new SoopRecordingService();
        File.WriteAllBytes(Path.Combine(folder, "other.mp4"), new byte[100]);
        var result = await service.RecordAsync(Tool, Tool, Request("missing"));
        Assert.Equal(RecordingCompletion.Failed, result.Completion);
    }

    [Theory]
    [InlineData("zero", RecordingOutputStatus.Empty)]
    [InlineData("error", RecordingOutputStatus.Partial)]
    [InlineData("invalid", RecordingOutputStatus.Partial)]
    [InlineData("notrack", RecordingOutputStatus.Partial)]
    [InlineData("short", RecordingOutputStatus.Partial)]
    [InlineData("unknown", RecordingOutputStatus.Unverified)]
    [InlineData("absent", RecordingOutputStatus.Unverified)]
    [InlineData("normal", RecordingOutputStatus.Verified)]
    public async Task ClassifiesOwnFile(string mode, RecordingOutputStatus expected)
    {
        using var service = new SoopRecordingService { FindProbe = () => mode == "absent" ? null : Tool };
        var result = await service.RecordAsync(Tool, Tool, Request(mode));
        Assert.Equal(expected, result.OutputStatus);
        Assert.Equal(mode == "normal", result.Completion == RecordingCompletion.Completed);
        Assert.Equal(mode == "zero" ? 0 : 100, result.Bytes);
        Assert.EndsWith(mode + ".mp4", Path.GetFileName(result.OutputPath));
    }

    [Fact]
    public async Task ParallelJobsWaitForBytesAndDrainOnStop()
    {
        using var first = new RecordingSessionViewModel("a", Request("stop")) { ProbeResolver = () => Tool };
        using var other = new RecordingSessionViewModel("b", Request("stop")) { ProbeResolver = () => Tool };
        var jobs = new[] { first, other };
        var tasks = jobs.Select(job => job.StartAsync(Tool, Tool, folder)).ToArray();
        try
        {
            foreach (var job in jobs)
            {
                job.Tick(DateTimeOffset.Now);
                Assert.Equal(RecordingSessionState.Connecting, job.State);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (jobs.Any(job => job.State != RecordingSessionState.Recording))
            {
                await Task.Delay(25, timeout.Token);
                foreach (var job in jobs) job.Tick(DateTimeOffset.Now);
            }
            Assert.NotEqual(first.OutputPath, other.OutputPath);
            Assert.Equal("100 B", first.FileSizeText);
            File.AppendAllText(first.OutputPath!, "abc");
            first.Tick(DateTimeOffset.Now);
            Assert.Equal("103 B", first.FileSizeText);
            Assert.Equal("100 B", other.FileSizeText);
        }
        finally
        {
            foreach (var job in jobs) job.RequestStop();
            await Task.WhenAll(tasks);
        }
        Assert.All(jobs, job => Assert.Equal(RecordingSessionState.Stopped, job.State));
    }

    [Fact]
    public async Task FiveProcessesDrainBeforeExit()
    {
        var services = Enumerable.Range(1, 5)
            .Select(_ => new SoopRecordingService { FindProbe = () => Tool }).ToArray();
        var request = Request("stop");
        var tasks = services.Select(s => s.RecordAsync(Tool, Tool, request)).ToArray();
        var guard = new RecordingExitGuard();
        var warnings = new List<string>();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (services.Any(s => s.OutputBytes <= 0)) await Task.Delay(25, timeout.Token);
            Assert.Equal(5, services.Select(s => s.OutputPath).Distinct().Count());
            Assert.True(await guard.PrepareAsync(tasks.Length, n => n == 5, () =>
            {
                foreach (var service in services) service.Stop();
                return Task.WhenAll(tasks);
            }, warnings.Add));
            Assert.Empty(warnings);
            Assert.All(tasks, task => Assert.True(task.IsCompletedSuccessfully));
            Assert.All(await Task.WhenAll(tasks), result => Assert.Equal(RecordingCompletion.Stopped, result.Completion));
            Assert.All(services, service => Assert.False(service.IsRecording));
        }
        finally
        {
            foreach (var service in services) service.Dispose();
            await Task.WhenAll(tasks);
        }
    }

    [Fact]
    public async Task UnresponsiveProcessIsForcedAndNeverVerified()
    {
        using var service = new SoopRecordingService
        {
            StopTimeout = TimeSpan.FromMilliseconds(150),
            FindProbe = () => Tool
        };
        var task = service.RecordAsync(Tool, Tool, Request("force"));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (service.OutputBytes <= 0) await Task.Delay(25, timeout.Token);
        }
        finally
        {
            service.Stop();
            await task;
        }
        var result = await task;
        Assert.True(result.Forced);
        Assert.EndsWith(" force.mp4", result.OutputPath);
        Assert.Equal(100, result.Bytes);
        Assert.Equal(RecordingOutputStatus.Partial, result.OutputStatus);
        Assert.False(service.IsRecording);
    }

    [Fact]
    public async Task HistorySeparatesRepeatedRunsAcrossFoldersAndCatalogRemoval()
    {
        var catalog = new RecordingCatalogStorageService(folder);
        File.WriteAllText(catalog.CatalogFilePath, """
            {"items":[{"id":"old","streamUrl":"https://play.sooplive.com/normal","qualityId":"best"}]}
            """);
        var history = new RecordingHistoryService(folder);
        Assert.Empty(history.Items);
        var old = Assert.Single(catalog.Load(folder).Items);
        using var session = new RecordingSessionViewModel(old.Id, Request("normal"))
            { History = history, ProbeResolver = () => Tool };
        var moved = Path.Combine(folder, "다른 폴더");
        foreach (var destination in new[] { folder, folder, moved })
        {
            var result = await session.StartAsync(Tool, Tool, destination, "privateUser", "secretPassword");
            Assert.Equal(RecordingCompletion.Completed, result.Completion);
        }
        var json = File.ReadAllText(Path.Combine(folder, "recording-history.json"));
        Assert.DoesNotContain("privateUser", json);
        Assert.DoesNotContain("secretPassword", json);
        catalog.Save(new(moved, []));
        Assert.Empty(catalog.Load(folder).Items);
        var loaded = new RecordingHistoryService(folder);
        Assert.Equal(3, loaded.Items.Count);
        Assert.Equal(3, loaded.Items.Select(i => i.Id).Distinct().Count());
        Assert.Equal(new[] { moved, folder, folder }, loaded.Items.Select(i => i.OutputFolder));
        foreach (var item in loaded.Items.ToArray())
        {
            Assert.Equal(old.Id, item.CatalogId);
            Assert.Equal(old.StreamUrl, item.StreamUrl);
            Assert.Equal(RecordingHistoryStatus.Completed, item.Status);
            Assert.StartsWith(item.Id.ToString("N"), Path.GetFileName(item.OutputPath));
            Assert.Equal(100, item.Bytes);
            Assert.True(item.FinishedAt >= item.StartedAt);
            Assert.NotEmpty(item.Message);
            loaded.Remove(item);
            Assert.Equal(100, File.ReadAllBytes(item.OutputPath!).Length);
        }
        Assert.Empty(new RecordingHistoryService(folder).Items);
    }

    [Fact]
    public async Task HistoryRestartsDuringFinalizationAndRetriesProbeWithoutModifyingFiles()
    {
        var history = new RecordingHistoryService(folder);
        using var session = new RecordingSessionViewModel("old", Request("normal"));
        var job = history.Begin(session);
        var target = Path.Combine(folder, $"{job:N} normal.mp4");
        var temp = target + ".part";
        File.WriteAllBytes(target, []);
        File.WriteAllBytes(temp, [1, 2, 3]);
        history.Update(job, target, 0, true);
        var restarted = new RecordingHistoryService(folder);
        Assert.Equal(RecordingHistoryStatus.Finalizing, Assert.Single(restarted.Items).Status);
        restarted.DetectInterruptions();
        var found = Assert.Single(restarted.Items);
        Assert.NotNull(found.InterruptionDetectedAt);
        Assert.Null(found.FinishedAt);
        Assert.Equal(temp, found.OutputPath);
        Assert.Equal(3, found.Bytes);
        Assert.Equal(RecordingHistoryStatus.Recoverable, found.Status);
        await restarted.RecheckAsync(found, () => null);
        var retry = new RecordingHistoryService(folder);
        Assert.Equal(RecordingHistoryStatus.NeedsVerification, retry.Items[0].Status);
        using var lifetime = new CancellationTokenSource();
        await retry.RecheckAsync(retry.Items[0], () => { lifetime.Cancel(); return Tool; }, lifetime.Token);
        Assert.Equal(RecordingHistoryStatus.NeedsVerification, retry.Items[0].Status);
        await retry.RecheckAsync(retry.Items[0], () => Tool);
        Assert.Equal(RecordingHistoryStatus.Rechecked, new RecordingHistoryService(folder).Items[0].Status);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(temp));
        Assert.Empty(File.ReadAllBytes(target));
    }

    [Fact]
    public Task HistoryWindowDetectsUnreportedPathsWithoutStartingRecordings() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var history = new RecordingHistoryService(folder);
            using var session = new RecordingSessionViewModel("old", Request("normal"));
            var empty = Path.Combine(folder, $"{history.Begin(session):N} zero.mp4");
            File.WriteAllBytes(empty, []);
            history.Begin(session);
            var partial = Path.Combine(folder, $"{history.Begin(session):N} invalid.ts");
            File.WriteAllBytes(partial, [9]);
            File.WriteAllBytes(Path.Combine(folder, "other.ts"), new byte[500]);
            var tools = new RecordingToolService(toolsFolder: folder);
            File.Copy(Tool, tools.ManagedFfprobePath);
            var window = new App.Views.RecordingWindow(null, new RecordingCatalogStorageService(folder),
                folder, null, tools) { ShowInTaskbar = false, Opacity = 0 };
            try
            {
                TestWindowHost.ShowHidden(window);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.False(window.HasActiveRecordings);
                Assert.Empty(window.RecordingListBox.Items);
                window.HistoryButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert.True(window.HistoryPanel.IsVisible);
                var entries = window.HistoryList.Items.Cast<RecordingHistoryEntry>().ToArray();
                Assert.Equal(new[] { RecordingHistoryStatus.Recoverable, RecordingHistoryStatus.Missing,
                    RecordingHistoryStatus.NeedsVerification }, entries.Select(e => e.Status));
                Assert.Equal(partial, entries[0].OutputPath);
                Assert.Equal(0, entries[2].Bytes);
            }
            finally { window.Close(); }
            var reopened = new RecordingHistoryService(folder);
            await reopened.RecheckAsync(reopened.Items[0], tools.FindFfprobeExecutable);
            Assert.Equal(RecordingHistoryStatus.Partial, reopened.Items[0].Status);
            reopened.Remove(reopened.Items[2]);
            Assert.Empty(File.ReadAllBytes(empty));
        });

    public void Dispose() => Directory.Delete(folder, true);
}
