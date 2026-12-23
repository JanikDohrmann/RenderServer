using System.Globalization;
using System.Text.RegularExpressions;

namespace RenderServer.Execution.Blender;

public sealed record ParsedBlenderSample(int Frame, int CurrentSample, int TotalSamples);
public sealed record ParsedBlenderSaved(string Path);
public sealed record ParsedBlenderTime(double TotalSeconds);

public static partial class BlenderOutputParser
{
    [GeneratedRegex(@"Fra:\s*(?<frame>\d+).*Sample\s+(?<cur>\d+)/(?<total>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex SampleRegex();

    [GeneratedRegex(@"Saved:\s+'(?<path>.+)'", RegexOptions.CultureInvariant)]
    private static partial Regex SavedRegex();

    [GeneratedRegex(@"Time:\s+(?<time>[\d:.]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TimeRegex();

    [GeneratedRegex(@"Blender\s+(?<ver>\d+\.\d+(?:\.\d+)?[^\r\n]*)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    public static ParsedBlenderSample? TryParseSample(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var match = SampleRegex().Match(line);
        if (!match.Success)
        {
            return null;
        }

        if (int.TryParse(match.Groups["frame"].Value, CultureInfo.InvariantCulture, out var frame) &&
            int.TryParse(match.Groups["cur"].Value, CultureInfo.InvariantCulture, out var cur) &&
            int.TryParse(match.Groups["total"].Value, CultureInfo.InvariantCulture, out var total) &&
            total > 0 && cur >= 0)
        {
            return new ParsedBlenderSample(frame, Math.Min(cur, total), total);
        }

        return null;
    }

    public static ParsedBlenderSaved? TryParseSaved(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var match = SavedRegex().Match(line);
        return match.Success ? new ParsedBlenderSaved(match.Groups["path"].Value) : null;
    }

    public static ParsedBlenderTime? TryParseTime(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var match = TimeRegex().Match(line);
        if (!match.Success)
        {
            return null;
        }

        var raw = match.Groups["time"].Value;
        var parts = raw.Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], CultureInfo.InvariantCulture, out var minutes) &&
            double.TryParse(parts[1], CultureInfo.InvariantCulture, out var seconds))
        {
            return new ParsedBlenderTime((minutes * 60.0) + seconds);
        }

        if (parts.Length == 3 &&
            int.TryParse(parts[0], CultureInfo.InvariantCulture, out var hours) &&
            int.TryParse(parts[1], CultureInfo.InvariantCulture, out var mins) &&
            double.TryParse(parts[2], CultureInfo.InvariantCulture, out var secs))
        {
            return new ParsedBlenderTime((hours * 3600.0) + (mins * 60.0) + secs);
        }

        return null;
    }

    public static string? TryParseVersion(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var match = VersionRegex().Match(output);
        return match.Success ? match.Groups["ver"].Value.Trim() : null;
    }

    public static bool IsMeaningfulProgressLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        return TryParseSample(line) is not null
               || TryParseSaved(line) is not null
               || line.Contains("Synchronizing object", StringComparison.OrdinalIgnoreCase)
               || line.Contains("Updating ", StringComparison.OrdinalIgnoreCase)
               || line.Contains("Building BVH", StringComparison.OrdinalIgnoreCase)
               || line.Contains("Denoising", StringComparison.OrdinalIgnoreCase)
               || line.Contains("Compositing", StringComparison.OrdinalIgnoreCase)
               || line.Contains("Loading render kernels", StringComparison.OrdinalIgnoreCase)
               || line.Contains("RenderServer:", StringComparison.OrdinalIgnoreCase);
    }
}
