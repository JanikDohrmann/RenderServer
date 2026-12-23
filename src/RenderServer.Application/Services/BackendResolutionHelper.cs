using RenderServer.Domain.Enums;

namespace RenderServer.Application.Services;

public static class BackendResolutionHelper
{
    public static string ResolveEffectiveBackendForNode(
        IReadOnlyList<string> nodeBackends,
        ComputeDevicePreference preference,
        string? jobResolvedBackend,
        BackendConsistencyPolicy consistencyPolicy)
    {
        if (consistencyPolicy == BackendConsistencyPolicy.StrictSameBackend &&
            !string.IsNullOrWhiteSpace(jobResolvedBackend))
        {
            return jobResolvedBackend;
        }

        var available = new HashSet<string>(nodeBackends, StringComparer.OrdinalIgnoreCase);

        string? PickFirst(params string[] ordered) =>
            ordered.FirstOrDefault(b => available.Contains(b));

        return preference switch
        {
            ComputeDevicePreference.Auto => PickFirst("OPTIX", "CUDA", "HIP", "ONEAPI", "CPU") ?? jobResolvedBackend ?? "CPU",
            ComputeDevicePreference.Gpu => PickFirst("OPTIX", "CUDA", "HIP", "ONEAPI") ?? jobResolvedBackend ?? "CPU",
            ComputeDevicePreference.Optix => "OPTIX",
            ComputeDevicePreference.Cuda => "CUDA",
            ComputeDevicePreference.Hip => "HIP",
            ComputeDevicePreference.OneApi => "ONEAPI",
            ComputeDevicePreference.Cpu => "CPU",
            _ => jobResolvedBackend ?? "CPU"
        };
    }
}
