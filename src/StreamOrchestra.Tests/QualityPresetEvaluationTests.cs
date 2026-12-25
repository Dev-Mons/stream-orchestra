using Xunit.Abstractions;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public class QualityPresetEvaluationTests(ITestOutputHelper output)
{
    // Local synthetic frame-buffer throughput. Exclude allocation and page faults from CPU timing.
    private void MeasureFrameWrites(int count, QualityPreset preset, int pixels)
    {
        var frames = Enumerable.Range(0, 3).Select(_ => new byte[pixels * 3 / 2]).ToArray();
        foreach (var buffer in frames) Array.Fill(buffer, (byte)1);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var repeats = Math.Max(1, 60000000 / pixels);
        var samples = new double[3];
        for (int run = 0; run < samples.Length; run++)
        {
            var start = process.TotalProcessorTime;
            for (int i = 0; i < 180 * repeats; i++) Array.Fill(frames[i % 3], (byte)i);
            samples[run] = (process.TotalProcessorTime - start).TotalMilliseconds / repeats;
        }
        Array.Sort(samples);
        output.WriteLine(FormattableString.Invariant(
            $"CPU {count} {preset} {samples[1]:F1} ms {frames.Sum(b => b.Length) / 1048576d:F1} MiB"));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(16)]
    public void Compare(int count)
    {
        var heights = new Dictionary<string, int>
        {
            ["q1440"] = 1440, ["original"] = 1080, ["hd4k"] = 720, ["hd"] = 540, ["sd"] = 360
        };
        foreach (var preset in Enum.GetValues<QualityPreset>())
        {
            int[] Frame(int selection) => Enumerable.Range(1, count).Select(id =>
                heights[SessionPolicy.Quality(preset, selection == id, "original", null)]).ToArray();
            var frame = Frame(1);
            var pixels = frame.Sum(h => h * h * 16 / 9);
            if (Environment.GetEnvironmentVariable("STREAM_ORCHESTRA_FRAME_BENCH") == "1")
                MeasureFrameWrites(count, preset, pixels);
            var switches = 0;
            var stalls = 0;
            var skew = 0;
            // Four bursts with three clicks each. Only the settled selection reaches the player.
            foreach (var id in new[] { 2, 3, 4, 1 })
            {
                var next = Frame(id);
                var waits = frame.Zip(next, (a,b) => a == b ? 0 : b > a ? 300 : 100).ToArray();
                switches += waits.Count(w => w > 0);
                var pauses = waits.Select(w => Math.Max(0, w - 200)).ToArray();
                stalls += pauses.Count(p => p > 0);
                skew = Math.Max(skew, pauses.Max() - pauses.Min());
                frame = next;
            }
            output.WriteLine(FormattableString.Invariant(
                $"{count} {preset} {pixels * 30 / 1e6:F1} {pixels * 4.5 / 1048576:F1} {pixels * 30 * 0.08 / 1e6:F1} {switches} {stalls} {skew}"));
            Assert.Equal(preset == QualityPreset.Uniform ? 0 : 8, switches);
            Assert.Equal(preset == QualityPreset.Uniform ? 0 : 4, stalls);
            Assert.Equal(preset == QualityPreset.Uniform ? 0 : 100, skew);
        }
    }
}
