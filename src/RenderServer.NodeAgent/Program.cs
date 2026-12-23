using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Execution.Blender;
using RenderServer.NodeAgent;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
builder.Services.AddWindowsService(options => options.ServiceName = "BlenderRenderServerNode");

builder.Services.AddOptions<NodeAgentOptions>()
    .Bind(builder.Configuration.GetSection(NodeAgentOptions.SectionName))
    .ValidateDataAnnotations();

builder.Services.AddOptions<BlenderOptions>()
    .Bind(builder.Configuration.GetSection(BlenderOptions.SectionName))
    .ValidateDataAnnotations();

builder.Services.AddSingleton<NodeLocalSecretStore>();
builder.Services.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<NodeLocalSecretStore>());
builder.Services.AddSingleton<NodeAttemptProgressCollector>();
builder.Services.AddSingleton<IRenderProgressReporter>(sp => sp.GetRequiredService<NodeAttemptProgressCollector>());
builder.Services.AddSingleton<IBlenderProfileResolver, BlenderProfileResolver>();
builder.Services.AddSingleton<IRenderExecutor, BlenderProcessRunner>();
builder.Services.AddSingleton<NodeSceneCache>();

builder.Services.AddSingleton(sp =>
{
    var opts = sp.GetRequiredService<IOptions<NodeAgentOptions>>().Value;
    var secretStore = sp.GetRequiredService<NodeLocalSecretStore>();
    var token = secretStore.GetNodeToken();

    var handler = new HttpClientHandler();
    if (!string.IsNullOrWhiteSpace(opts.TrustedCertificateThumbprint))
    {
        var expectedThumb = opts.TrustedCertificateThumbprint.Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
        {
            if (errors == SslPolicyErrors.None)
            {
                return true;
            }

            if (cert is null)
            {
                return false;
            }

            using var x509 = new X509Certificate2(cert);
            var actualSha256 = Convert.ToHexStringLower(x509.GetCertHash(HashAlgorithmName.SHA256));
            return string.Equals(actualSha256, expectedThumb, StringComparison.OrdinalIgnoreCase);
        };
    }

    var client = new HttpClient(handler)
    {
        BaseAddress = new Uri(opts.ControllerBaseUrl, UriKind.Absolute),
        Timeout = TimeSpan.FromMinutes(15)
    };

    if (!string.IsNullOrWhiteSpace(token))
    {
        client.DefaultRequestHeaders.Add("X-Node-Token", token);
    }

    return new NodeControllerClient(client);
});

builder.Services.AddHostedService<NodeAgentWorker>();

using var host = builder.Build();

if (await TryRunNodeCliAsync(args, host.Services))
{
    return;
}

await host.RunAsync();

static async Task<bool> TryRunNodeCliAsync(string[] cliArgs, IServiceProvider services)
{
    if (cliArgs.Length == 0)
    {
        return false;
    }

    var store = services.GetRequiredService<NodeLocalSecretStore>();
    if (cliArgs[0].Equals("--setup-token", StringComparison.OrdinalIgnoreCase))
    {
        if (cliArgs.Length < 2 || string.IsNullOrWhiteSpace(cliArgs[1]))
        {
            Console.Error.WriteLine("Verwendung: --setup-token <rsn_...> [--machine-scope]");
            Environment.ExitCode = 1;
            return true;
        }

        var machine = cliArgs.Skip(2).Any(a => a.Equals("--machine-scope", StringComparison.OrdinalIgnoreCase));
        await store.SetNodeTokenAsync(cliArgs[1], machine);
        Console.WriteLine("Node-Token erfolgreich gespeichert.");
        return true;
    }

    if (cliArgs[0].Equals("--setup-blender-account-password", StringComparison.OrdinalIgnoreCase))
    {
        if (cliArgs.Length < 2 || string.IsNullOrEmpty(cliArgs[1]))
        {
            Console.Error.WriteLine("Verwendung: --setup-blender-account-password <Passwort> [--machine-scope]");
            Environment.ExitCode = 1;
            return true;
        }

        var machine = cliArgs.Skip(2).Any(a => a.Equals("--machine-scope", StringComparison.OrdinalIgnoreCase));
        await store.SetBlenderExecutionPasswordAsync(cliArgs[1], machine);
        Console.WriteLine("Passwort für das Blender-Ausführungskonto gespeichert.");
        return true;
    }

    return false;
}
