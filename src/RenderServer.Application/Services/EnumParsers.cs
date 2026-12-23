using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;

namespace RenderServer.Application.Services;

public static class EnumParsers
{
    public static ComputeDevicePreference ParseComputeDevice(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ComputeDevicePreference.Auto;
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "AUTO" => ComputeDevicePreference.Auto,
            "GPU" => ComputeDevicePreference.Gpu,
            "OPTIX" => ComputeDevicePreference.Optix,
            "CUDA" => ComputeDevicePreference.Cuda,
            "HIP" => ComputeDevicePreference.Hip,
            "ONEAPI" => ComputeDevicePreference.OneApi,
            "CPU" => ComputeDevicePreference.Cpu,
            _ => throw new DomainValidationException(
                $"Ungültiges ComputeDevice '{value}'. Zulässig: Auto, GPU, OPTIX, CUDA, HIP, ONEAPI, CPU.")
        };
    }

    public static string FormatComputeDevice(ComputeDevicePreference value) => value switch
    {
        ComputeDevicePreference.Auto => "Auto",
        ComputeDevicePreference.Gpu => "GPU",
        ComputeDevicePreference.Optix => "OPTIX",
        ComputeDevicePreference.Cuda => "CUDA",
        ComputeDevicePreference.Hip => "HIP",
        ComputeDevicePreference.OneApi => "ONEAPI",
        ComputeDevicePreference.Cpu => "CPU",
        _ => "Auto"
    };

    public static RenderOutputFormat ParseOutputFormat(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return RenderOutputFormat.Png;
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "PNG" => RenderOutputFormat.Png,
            "OPEN_EXR" or "OPENEXR" or "EXR" => RenderOutputFormat.OpenExr,
            _ => throw new DomainValidationException(
                $"Ungültiges OutputFormat '{value}'. Zulässig: PNG, OPEN_EXR.")
        };
    }

    public static string FormatOutputFormat(RenderOutputFormat format) => format switch
    {
        RenderOutputFormat.Png => "PNG",
        RenderOutputFormat.OpenExr => "OPEN_EXR",
        _ => "PNG"
    };

    public static BlenderVersionMatchPolicy ParseVersionMatchPolicy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return BlenderVersionMatchPolicy.Exact;
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "EXACT" => BlenderVersionMatchPolicy.Exact,
            "ALLOWPATCHDIFFERENCE" or "PATCH" => BlenderVersionMatchPolicy.AllowPatchDifference,
            _ => throw new DomainValidationException(
                $"Ungültige BlenderVersionMatchPolicy '{value}'. Zulässig: Exact, AllowPatchDifference.")
        };
    }

    public static BackendConsistencyPolicy ParseBackendConsistencyPolicy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return BackendConsistencyPolicy.StrictSameBackend;
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "STRICTSAMEBACKEND" or "STRICT" => BackendConsistencyPolicy.StrictSameBackend,
            "ALLOWPERNODEBACKEND" or "PERNODE" => BackendConsistencyPolicy.AllowPerNodeBackend,
            _ => throw new DomainValidationException(
                $"Ungültige BackendConsistencyPolicy '{value}'. Zulässig: StrictSameBackend, AllowPerNodeBackend.")
        };
    }

    public static NodeSchedulingMode ParseNodeSchedulingMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainValidationException("SchedulingMode darf nicht leer sein. Zulässig: Enabled, Draining, Disabled.");
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "ENABLED" => NodeSchedulingMode.Enabled,
            "DRAINING" => NodeSchedulingMode.Draining,
            "DISABLED" => NodeSchedulingMode.Disabled,
            _ => throw new DomainValidationException(
                $"Ungültiger SchedulingMode '{value}'. Zulässig: Enabled, Draining, Disabled.")
        };
    }
}
