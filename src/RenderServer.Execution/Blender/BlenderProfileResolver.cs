using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.System;

namespace RenderServer.Execution.Blender;

public sealed class BlenderProfileResolver : IBlenderProfileResolver, IDisposable
{
    private readonly BlenderOptions _options;
    private readonly ISecretStore _secretStore;
    private readonly ILogger<BlenderProfileResolver> _logger;
    private readonly ConcurrentDictionary<string, BlenderProfileStatusDto> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public BlenderProfileResolver(
        IOptions<BlenderOptions> options,
        ISecretStore secretStore,
        ILogger<BlenderProfileResolver> logger)
    {
        _options = options.Value;
        _secretStore = secretStore;
        _logger = logger;
    }

    public void Dispose() => _refreshLock.Dispose();

    public async Task<IReadOnlyList<BlenderProfileStatusDto>> GetProfilesAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && _cache.Count == _options.Profiles.Count && !_cache.IsEmpty)
        {
            return _cache.Values.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
        }

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _cache.Count == _options.Profiles.Count && !_cache.IsEmpty)
            {
                return _cache.Values.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
            }

            _cache.Clear();
            foreach (var (key, cfg) in _options.Profiles)
            {
                var status = await ProbeProfileAsync(key, cfg, cancellationToken);
                _cache[key] = status;
            }

            return _cache.Values.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<BlenderProfileStatusDto?> GetProfileAsync(
        string profileKey,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profileKey))
        {
            profileKey = _options.DefaultProfile;
        }

        if (!_options.Profiles.TryGetValue(profileKey, out var cfg))
        {
            return null;
        }

        if (!forceRefresh && _cache.TryGetValue(profileKey, out var cached))
        {
            return cached;
        }

        var probed = await ProbeProfileAsync(profileKey, cfg, cancellationToken);
        _cache[profileKey] = probed;
        return probed;
    }

    private async Task<BlenderProfileStatusDto> ProbeProfileAsync(
        string key,
        BlenderProfileConfig cfg,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var displayName = string.IsNullOrWhiteSpace(cfg.DisplayName) ? key : cfg.DisplayName;

        if (string.IsNullOrWhiteSpace(cfg.ExecutablePath) || !File.Exists(cfg.ExecutablePath))
        {
            return new BlenderProfileStatusDto(
                key,
                displayName,
                cfg.ExecutablePath ?? string.Empty,
                false,
                null,
                [],
                [],
                $"Blender-Executable nicht gefunden: '{cfg.ExecutablePath}'.",
                now);
        }

        var tmpDir = Path.Combine(Path.GetTempPath(), "RenderServer_Probe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);

        try
        {
            var scriptPath = BlenderProcessRunner.GetOverrideScriptPath();
            var configPath = Path.Combine(tmpDir, "probe_config.json");
            var resultPath = Path.Combine(tmpDir, "probe_result.json");

            var probeCfg = new { mode = "probe", resultPath };
            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(probeCfg), cancellationToken);

            var psi = BlenderProcessRunner.CreateSanitizedStartInfo(cfg.ExecutablePath, tmpDir);
            psi.ArgumentList.Add("--background");
            psi.ArgumentList.Add("--factory-startup");
            psi.ArgumentList.Add("--disable-autoexec");
            psi.ArgumentList.Add("--python-exit-code");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("--python");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(configPath);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));

            var dedicatedPassword = string.IsNullOrWhiteSpace(_options.ExecutionUsername)
                ? null
                : _secretStore.GetBlenderExecutionPassword();

            using var proc = ManagedBlenderProcess.Start(
                psi,
                _options.UseRestrictedToken,
                _options.RequireWindowsJobObject,
                _options.ExecutionUsername,
                _options.ExecutionDomain,
                dedicatedPassword);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // External cancellation (e.g. host shutdown or request abort) must NOT poison the profile cache
                proc.KillEntireTree();
                throw;
            }
            catch (OperationCanceledException)
            {
                proc.KillEntireTree();
                return new BlenderProfileStatusDto(
                    key, displayName, cfg.ExecutablePath, false, null, [], [],
                    "Zeitüberschreitung beim Prüfen des Blender-Profils.", now);
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var exitCode = proc.TryGetExitCode() ?? -1;

            if (exitCode != 0 || !File.Exists(resultPath))
            {
                var errMsg = string.IsNullOrWhiteSpace(stderr)
                    ? $"Blender-Prüflauf beendet mit Exit-Code {exitCode}."
                    : stderr.Trim();
                return new BlenderProfileStatusDto(
                    key, displayName, cfg.ExecutablePath, false, BlenderOutputParser.TryParseVersion(stdout), [], [],
                    errMsg, now);
            }

            var json = await File.ReadAllTextAsync(resultPath, cancellationToken);
            var parsed = JsonSerializer.Deserialize<ProbeResultPayload>(json, JsonOpts);
            var version = parsed?.Version ?? BlenderOutputParser.TryParseVersion(stdout) ?? "Unbekannt";
            var backends = parsed?.AvailableBackends ?? ["CPU"];
            var devices = parsed?.Devices?
                .Select(d => new BlenderDeviceDto(d.Backend, d.Name, d.IsGpu))
                .ToList() ?? [new BlenderDeviceDto("CPU", "CPU", false)];

            return new BlenderProfileStatusDto(
                key,
                displayName,
                cfg.ExecutablePath,
                true,
                version,
                backends,
                devices,
                null,
                now);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fehler beim Prüfen des Blender-Profils '{ProfileKey}'.", key);
            return new BlenderProfileStatusDto(
                key, displayName, cfg.ExecutablePath, false, null, [], [],
                ex.Message, now);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class ProbeResultPayload
    {
        public string? Version { get; set; }
        public List<string>? AvailableBackends { get; set; }
        public List<ProbeDevicePayload>? Devices { get; set; }
    }

    private sealed class ProbeDevicePayload
    {
        public string Backend { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsGpu { get; set; }
    }
}
