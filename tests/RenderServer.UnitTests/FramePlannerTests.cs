using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Domain.Planning;

namespace RenderServer.UnitTests;

public sealed class FramePlannerTests
{
    [Fact]
    public void BuildFrameList_And_SplitIntoChunks_MatchesConceptExample()
    {
        var frames = FramePlanner.BuildFrameList(frameStart: 1, frameEnd: 10, frameStep: 2, maxFramesPerJob: 100);
        Assert.Equal([1, 3, 5, 7, 9], frames);

        var chunks = FramePlanner.SplitIntoChunks(frames, chunkSize: 3);
        Assert.Equal(2, chunks.Count);
        Assert.Equal([1, 3, 5], chunks[0]);
        Assert.Equal([7, 9], chunks[1]);
    }

    [Fact]
    public void BuildFrameList_AllowsFrameZero()
    {
        var frames = FramePlanner.BuildFrameList(0, 4, 2, 10);
        Assert.Equal([0, 2, 4], frames);
    }

    [Theory]
    [InlineData(-1, 5, 1, 100)]
    [InlineData(5, 4, 1, 100)]
    [InlineData(1, 5, 0, 100)]
    [InlineData(1, 20, 1, 10)]
    public void BuildFrameList_InvalidInputs_ThrowsDomainValidation(int start, int end, int step, int max)
    {
        Assert.Throws<DomainValidationException>(() => FramePlanner.BuildFrameList(start, end, step, max));
    }

    [Theory]
    [InlineData(RenderOutputFormat.Png, null, 8)]
    [InlineData(RenderOutputFormat.Png, 16, 16)]
    [InlineData(RenderOutputFormat.OpenExr, null, 16)]
    [InlineData(RenderOutputFormat.OpenExr, 32, 32)]
    public void ResolveColorDepth_ValidValues(RenderOutputFormat format, int? requested, int expected)
    {
        Assert.Equal(expected, FramePlanner.ResolveColorDepth(format, requested));
    }

    [Theory]
    [InlineData(RenderOutputFormat.Png, 32)]
    [InlineData(RenderOutputFormat.OpenExr, 8)]
    public void ResolveColorDepth_InvalidValues_Throws(RenderOutputFormat format, int requested)
    {
        Assert.Throws<DomainValidationException>(() => FramePlanner.ResolveColorDepth(format, requested));
    }

    [Fact]
    public void CalculateJobProgress_NeverReaches100UntilCompleted()
    {
        var runningFull = FramePlanner.CalculateJobProgress(RenderJobStatus.Running, 5, 5, 0.99);
        Assert.True(runningFull < 100.0);

        var completed = FramePlanner.CalculateJobProgress(RenderJobStatus.Completed, 5, 5, 0.0);
        Assert.Equal(100.0, completed);
    }
}
