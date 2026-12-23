using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;

namespace RenderServer.Domain.Planning;

public static class FramePlanner
{
    public static IReadOnlyList<int> BuildFrameList(int frameStart, int frameEnd, int frameStep, int maxFramesPerJob)
    {
        if (frameStart < 0)
        {
            throw new DomainValidationException("FrameStart muss größer oder gleich 0 sein.");
        }

        if (frameEnd < frameStart)
        {
            throw new DomainValidationException("FrameEnd muss größer oder gleich FrameStart sein.");
        }

        if (frameStep < 1)
        {
            throw new DomainValidationException("FrameStep muss mindestens 1 sein.");
        }

        if (maxFramesPerJob < 1)
        {
            throw new DomainValidationException("MaxFramesPerJob muss mindestens 1 sein.");
        }

        var count = ((long)(frameEnd - frameStart) / frameStep) + 1;
        if (count > maxFramesPerJob)
        {
            throw new DomainValidationException(
                $"Der Job fordert {count} Frames an und überschreitet das Limit von {maxFramesPerJob} Frames.");
        }

        var frames = new List<int>((int)count);
        for (var f = frameStart; f <= frameEnd; f += frameStep)
        {
            frames.Add(f);
            if (int.MaxValue - frameStep < f)
            {
                break;
            }
        }

        return frames;
    }

    public static IReadOnlyList<IReadOnlyList<int>> SplitIntoChunks(IReadOnlyList<int> frames, int chunkSize)
    {
        if (chunkSize < 1)
        {
            throw new DomainValidationException("ChunkSize muss mindestens 1 sein.");
        }

        if (frames.Count == 0)
        {
            return [];
        }

        var chunks = new List<IReadOnlyList<int>>((frames.Count + chunkSize - 1) / chunkSize);
        for (var i = 0; i < frames.Count; i += chunkSize)
        {
            var len = Math.Min(chunkSize, frames.Count - i);
            var chunk = new int[len];
            for (var j = 0; j < len; j++)
            {
                chunk[j] = frames[i + j];
            }

            chunks.Add(chunk);
        }

        return chunks;
    }

    public static int ResolveColorDepth(RenderOutputFormat format, int? requestedColorDepth)
    {
        return format switch
        {
            RenderOutputFormat.Png => requestedColorDepth switch
            {
                null => 8,
                8 or 16 => requestedColorDepth.Value,
                _ => throw new DomainValidationException("Für PNG sind nur 8 oder 16 Bit Farbtiefe zulässig.")
            },
            RenderOutputFormat.OpenExr => requestedColorDepth switch
            {
                null => 16,
                16 or 32 => requestedColorDepth.Value,
                _ => throw new DomainValidationException("Für OPEN_EXR sind nur 16 oder 32 Bit Farbtiefe zulässig.")
            },
            _ => throw new DomainValidationException($"Unbekanntes Ausgabeformat: {format}.")
        };
    }

    public static double CalculateJobProgress(
        RenderJobStatus jobStatus,
        int totalRequestedFrames,
        int publishedUniqueFrames,
        double inFlightFrameFraction)
    {
        if (jobStatus == RenderJobStatus.Completed)
        {
            return 100.0;
        }

        if (totalRequestedFrames <= 0)
        {
            return 0.0;
        }

        var clampedFraction = Math.Clamp(inFlightFrameFraction, 0.0, 0.99);
        var effectiveCompleted = Math.Min(totalRequestedFrames, publishedUniqueFrames + clampedFraction);
        var percent = (effectiveCompleted / totalRequestedFrames) * 100.0;

        // Erst Completed darf exakt 100 % anzeigen
        return Math.Round(Math.Clamp(percent, 0.0, 99.9), 1);
    }

    public static string GetExpectedFileExtension(RenderOutputFormat format) => format switch
    {
        RenderOutputFormat.Png => ".png",
        RenderOutputFormat.OpenExr => ".exr",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
    };

    public static string GetExpectedContentType(RenderOutputFormat format) => format switch
    {
        RenderOutputFormat.Png => "image/png",
        RenderOutputFormat.OpenExr => "image/x-exr",
        _ => "application/octet-stream"
    };

    public static string FormatFrameFileName(int frameNumber, RenderOutputFormat format)
    {
        var ext = GetExpectedFileExtension(format);
        return $"frame_{frameNumber:D4}{ext}";
    }
}
