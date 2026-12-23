using System.ComponentModel.DataAnnotations;
using System.Reflection;

namespace RenderServer.NodeAgent;

public sealed class NodeAgentOptions
{
    public const string SectionName = "NodeAgent";

    public string NodeName { get; set; } = Environment.MachineName;
    public string ControllerBaseUrl { get; set; } = "https://localhost:5001";
    public string? TrustedCertificateThumbprint { get; set; }
    public string? NodeToken { get; set; }
    public string TokenFilePath { get; set; } = "secrets/node-token.dat";
    public string WorkDirectory { get; set; } = "work";
    public string CacheDirectory { get; set; } = "cache";

    [Range(1, 10000)]
    public double MaxCacheSizeGb { get; set; } = 25;

    [Range(0, 10000)]
    public double MinFreeDiskSpaceGb { get; set; } = 1;

    [Range(1, 16)]
    public int MaxConcurrentTasks { get; set; } = 1;

    [Range(100, 30000)]
    public int PollIntervalMilliseconds { get; set; } = 1000;

    public int MaxArchiveEntries { get; set; } = 20000;
    public long MaxExtractedBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    public List<string> Tags { get; set; } = [];
    public string AgentVersion { get; set; } = ResolveDefaultAgentVersion();

    private static string ResolveDefaultAgentVersion()
    {
        var infoVer = typeof(NodeAgentOptions).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }

        return typeof(NodeAgentOptions).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }
}
