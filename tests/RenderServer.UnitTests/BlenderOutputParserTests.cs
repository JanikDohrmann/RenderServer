using RenderServer.Execution.Blender;

namespace RenderServer.UnitTests;

public sealed class BlenderOutputParserTests
{
    [Theory]
    [InlineData("Fra:12 Mem:412.50M (Peak 500M) | Time:00:04.12 | Sample 64/128", 12, 64, 128)]
    [InlineData("Fra: 1 Mem:64.00M | Remaining:00:01.00 | Sample 2/6", 1, 2, 6)]
    [InlineData("Fra:0 Mem:80.00M | Sample 1/1", 0, 1, 1)]
    public void TryParseSample_ParsesBothSpacedAndCompactFormats(string line, int frame, int cur, int total)
    {
        var parsed = BlenderOutputParser.TryParseSample(line);
        Assert.NotNull(parsed);
        Assert.Equal(frame, parsed.Frame);
        Assert.Equal(cur, parsed.CurrentSample);
        Assert.Equal(total, parsed.TotalSamples);
    }

    [Fact]
    public void TryParseSaved_ExtractsPath()
    {
        var parsed = BlenderOutputParser.TryParseSaved("Saved: 'C:\\render\\frame_0001.exr'");
        Assert.NotNull(parsed);
        Assert.Equal("C:\\render\\frame_0001.exr", parsed.Path);
    }

    [Theory]
    [InlineData("Time: 00:14.25 (Saving: 00:00.12)", 14.25)]
    [InlineData("Time: 01:02:05.50", 3725.5)]
    public void TryParseTime_ParsesMinutesAndHours(string line, double expectedSeconds)
    {
        var parsed = BlenderOutputParser.TryParseTime(line);
        Assert.NotNull(parsed);
        Assert.Equal(expectedSeconds, parsed.TotalSeconds, precision: 2);
    }

    [Fact]
    public void TryParseVersion_ParsesBlender531()
    {
        var ver = BlenderOutputParser.TryParseVersion("Blender 5.3.1\n\tbuild date: 2026-10-01");
        Assert.Equal("5.3.1", ver);
    }

    [Fact]
    public void ComputeEffectiveTaskTimeoutMinutes_RespectsFixedPerFrameAndUnlimitedModes()
    {
        // Explicit fixed TaskTimeoutMinutes always wins
        Assert.Equal(90, BlenderProcessRunner.ComputeEffectiveTaskTimeoutMinutes(90, 360, 4));

        // TaskTimeoutMinutes=0 scales PerFrameTimeoutMinutes by pending frame count (capped at 7 days)
        Assert.Equal(360, BlenderProcessRunner.ComputeEffectiveTaskTimeoutMinutes(0, 360, 1));
        Assert.Equal(1440, BlenderProcessRunner.ComputeEffectiveTaskTimeoutMinutes(0, 360, 4));
        Assert.Equal(10080, BlenderProcessRunner.ComputeEffectiveTaskTimeoutMinutes(0, 360, 100));

        // Both 0 disables hard task timeout (relying solely on StallTimeoutMinutes)
        Assert.Null(BlenderProcessRunner.ComputeEffectiveTaskTimeoutMinutes(0, 0, 4));
    }

    [Fact]
    public void TryExtractFrameNumberFromPath_ExtractsExrAndPngFrameNumbers()
    {
        Assert.True(BlenderProcessRunner.TryExtractFrameNumberFromPath(@"C:\work\att_1\frame_0349.exr", out var f1));
        Assert.Equal(349, f1);

        Assert.True(BlenderProcessRunner.TryExtractFrameNumberFromPath("/tmp/att/frame_0001.png", out var f2));
        Assert.Equal(1, f2);

        Assert.False(BlenderProcessRunner.TryExtractFrameNumberFromPath(@"C:\work\att_1\preview_0001.png", out _));
        Assert.False(BlenderProcessRunner.TryExtractFrameNumberFromPath("", out _));
    }
}
