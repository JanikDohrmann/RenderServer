using System.Text.Json;
using RenderServer.Contracts.Nodes;
using RenderServer.Domain.Entities;
using RenderServer.Domain.Enums;

namespace RenderServer.Infrastructure.Services;

public static class CapabilityMatcher
{
    public static NodeCapabilitiesDto ParseCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new NodeCapabilitiesDto([], []);
        }

        try
        {
            return JsonSerializer.Deserialize<NodeCapabilitiesDto>(json) ?? new NodeCapabilitiesDto([], []);
        }
        catch
        {
            return new NodeCapabilitiesDto([], []);
        }
    }

    public static bool MatchesVersion(
        string? nodeVersion,
        string? expectedVersion,
        BlenderVersionMatchPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(expectedVersion))
        {
            return !string.IsNullOrWhiteSpace(nodeVersion);
        }

        if (string.IsNullOrWhiteSpace(nodeVersion))
        {
            return false;
        }

        var a = nodeVersion.Trim();
        var b = expectedVersion.Trim();

        if (policy == BlenderVersionMatchPolicy.Exact)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        // AllowPatchDifference: Major.Minor must match exactly
        return string.Equals(ExtractMajorMinor(a), ExtractMajorMinor(b), StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesBackendForValidation(
        IReadOnlyList<string> nodeBackends,
        ComputeDevicePreference preference)
    {
        var backends = new HashSet<string>(nodeBackends, StringComparer.OrdinalIgnoreCase);
        return preference switch
        {
            ComputeDevicePreference.Auto => backends.Count > 0,
            ComputeDevicePreference.Cpu => backends.Contains("CPU"),
            ComputeDevicePreference.Gpu => backends.Any(b => !string.Equals(b, "CPU", StringComparison.OrdinalIgnoreCase)),
            ComputeDevicePreference.Optix => backends.Contains("OPTIX"),
            ComputeDevicePreference.Cuda => backends.Contains("CUDA"),
            ComputeDevicePreference.Hip => backends.Contains("HIP"),
            ComputeDevicePreference.OneApi => backends.Contains("ONEAPI"),
            _ => false
        };
    }

    public static bool MatchesBackendForRender(
        IReadOnlyList<string> nodeBackends,
        ComputeDevicePreference preference,
        string? resolvedJobBackend,
        BackendConsistencyPolicy consistencyPolicy)
    {
        var backends = new HashSet<string>(nodeBackends, StringComparer.OrdinalIgnoreCase);

        if (consistencyPolicy == BackendConsistencyPolicy.StrictSameBackend &&
            !string.IsNullOrWhiteSpace(resolvedJobBackend))
        {
            return backends.Contains(resolvedJobBackend);
        }

        // AllowPerNodeBackend: satisfy the job's requested ComputeDevice preference
        return MatchesBackendForValidation(nodeBackends, preference);
    }

    public static bool CanNodeValidateJob(NodeCapabilitiesDto capabilities, RenderJob job)
    {
        var profile = capabilities.Profiles.FirstOrDefault(p =>
            string.Equals(p.Key, job.BlenderProfileKey, StringComparison.OrdinalIgnoreCase));
        if (profile is null || string.IsNullOrWhiteSpace(profile.DetectedVersion))
        {
            return false;
        }

        return MatchesBackendForValidation(profile.AvailableBackends, job.ComputeDevice);
    }

    public static bool CanNodeRenderJob(NodeCapabilitiesDto capabilities, RenderJob job)
    {
        var profile = capabilities.Profiles.FirstOrDefault(p =>
            string.Equals(p.Key, job.BlenderProfileKey, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            return false;
        }

        if (!MatchesVersion(profile.DetectedVersion, job.BlenderVersion, job.BlenderVersionMatchPolicy))
        {
            return false;
        }

        return MatchesBackendForRender(
            profile.AvailableBackends,
            job.ComputeDevice,
            job.ResolvedBackend,
            job.BackendConsistencyPolicy);
    }

    public static string ExtractMajorMinor(string version)
    {
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : version.Trim();
    }
}
