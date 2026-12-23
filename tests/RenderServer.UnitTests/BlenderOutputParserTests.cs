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
}
