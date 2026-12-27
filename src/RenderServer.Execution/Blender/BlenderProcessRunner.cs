using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Application.Services;
using RenderServer.Contracts.Events;
using RenderServer.Contracts.Jobs;
using RenderServer.Domain.Planning;

namespace RenderServer.Execution.Blender;

public sealed class BlenderProcessRunner : IRenderExecutor
{
    private readonly BlenderOptions _options;
    private readonly ISecretStore _secretStore;
    private readonly IRenderProgressReporter _progressReporter;
    private readonly ILogger<BlenderProcessRunner> _logger;

    private static readonly string[] SafeEnvironmentVariables =
    [
        "PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMDATA", "COMMONPROGRAMFILES",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
        "LOCALAPPDATA", "APPDATA", "USERPROFILE",
        "CUDA_PATH", "CUDA_VISIBLE_DEVICES", "OPTIX_CACHE_PATH", "HIP_VISIBLE_DEVICES"
    ];

    public BlenderProcessRunner(
        IOptions<BlenderOptions> options,
        ISecretStore secretStore,
        IRenderProgressReporter progressReporter,
        ILogger<BlenderProcessRunner> logger)
    {
        _options = options.Value;
        _secretStore = secretStore;
        _progressReporter = progressReporter;
        _logger = logger;
    }

    public static string GetOverrideScriptPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidate = Path.Combine(baseDir, "Blender", "Scripts", "render_override.py");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        throw new FileNotFoundException($"Serverseitiges Blender-Override-Skript nicht gefunden: '{candidate}'.");
    }

    public static ProcessStartInfo CreateSanitizedStartInfo(string executablePath, string attemptTempDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = attemptTempDir
        };

        // Scrub all inherited secrets/config environment variables before launching Blender
        psi.Environment.Clear();
        foreach (var name in SafeEnvironmentVariables)
        {
            var val = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(val))
            {
                psi.Environment[name] = val;
            }
        }

        Directory.CreateDirectory(attemptTempDir);
        psi.Environment["TEMP"] = attemptTempDir;
        psi.Environment["TMP"] = attemptTempDir;
        psi.Environment["BLENDER_USER_SCRIPTS"] = string.Empty;
        return psi;
    }

    public async Task<BlenderValidationResult> ValidateSceneAsync(
        BlenderValidationRequest request,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(request.WorkDirectory);
        var tempDir = Path.Combine(request.WorkDirectory, "temp");
        var configPath = Path.Combine(request.WorkDirectory, "validate_config.json");
        var resultPath = Path.Combine(request.WorkDirectory, "validate_result.json");
        var scriptPath = GetOverrideScriptPath();

        var sceneRootDir = Path.GetDirectoryName(request.SceneAbsolutePath);
        // Walk up to the "scene" root directory so relative assets in sibling folders are allowed
        var sceneAnchor = FindSceneRootDirectory(request.SceneAbsolutePath) ?? sceneRootDir;

        var configPayload = new
        {
            mode = "validate",
            resultPath,
            sceneRootDir = sceneAnchor,
            computeDevice = EnumParsers.FormatComputeDevice(request.ComputeDevice),
            outputFormat = EnumParsers.FormatOutputFormat(request.OutputFormat),
            colorDepth = request.ColorDepth,
            overrides = request.Overrides
        };

        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(configPayload, JsonOpts), cancellationToken);

        var psi = CreateSanitizedStartInfo(request.ExecutablePath, tempDir);
        psi.ArgumentList.Add("--background");
        psi.ArgumentList.Add("--factory-startup");
        psi.ArgumentList.Add("--disable-autoexec");
        psi.ArgumentList.Add(request.SceneAbsolutePath);
        psi.ArgumentList.Add("--python-exit-code");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("--python");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(configPath);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMinutes(_options.ValidationTimeoutMinutes));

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

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            proc.KillEntireTree();
            return new BlenderValidationResult(
                false, null, null, null, null, null, null, [],
                $"Zeitüberschreitung beim Szenen-Prüflauf nach {_options.ValidationTimeoutMinutes} Minuten.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var exitCode = proc.TryGetExitCode() ?? -1;

        if (exitCode != 0 || !File.Exists(resultPath))
        {
            var err = ExtractMeaningfulError(stderr, stdout, exitCode);
            return new BlenderValidationResult(false, null, null, null, null, null, null, [], err);
        }

        var json = await File.ReadAllTextAsync(resultPath, cancellationToken);
        var parsed = JsonSerializer.Deserialize<ValidateResultPayload>(json, JsonOpts);
        if (parsed is null)
        {
            return new BlenderValidationResult(false, null, null, null, null, null, null, [], "Validierungsergebnis konnte nicht gelesen werden.");
        }

        var missing = parsed.MissingAssets ?? [];
        var effectiveJson = parsed.EffectiveSettings is not null
            ? JsonSerializer.Serialize(parsed.EffectiveSettings)
            : null;

        return new BlenderValidationResult(
            parsed.IsValid && missing.Count == 0,
            parsed.Version,
            parsed.ResolvedBackend,
            parsed.FallbackReason,
            effectiveJson,
            parsed.EffectiveSettings?.EffectiveWidth,
            parsed.EffectiveSettings?.EffectiveHeight,
            missing,
            missing.Count > 0 ? $"Es fehlen {missing.Count} externe Ressourcen in der Szene." : null);
    }

    public async Task<RenderExecutionResult> ExecuteTaskAsync(
        RenderExecutionRequest request,
        Func<int, string, string?, CancellationToken, Task<bool>> onFrameRendered,
        CancellationToken userCancelToken,
        CancellationToken hostShutdownToken = default)
    {
        var task = request.Task;
        var tempDir = Path.Combine(request.AttemptDirectory, "temp");
        var previewDir = Path.Combine(request.AttemptDirectory, "previews");
        var configPath = Path.Combine(request.AttemptDirectory, "override_config.json");
        var resultPath = Path.Combine(request.AttemptDirectory, "render_meta.json");
        var scriptPath = GetOverrideScriptPath();

        Directory.CreateDirectory(request.AttemptDirectory);
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(previewDir);

        RenderOverridesDto? overrides = null;
        if (!string.IsNullOrWhiteSpace(task.RequestedOverridesJson))
        {
            overrides = JsonSerializer.Deserialize<RenderOverridesDto>(task.RequestedOverridesJson, JsonOpts);
        }

        var outputPrefix = Path.Combine(request.AttemptDirectory, "frame_####");
        var configPayload = new
        {
            mode = "render",
            resultPath,
            outputPrefix,
            previewDir,
            previewMaxDimension = 640,
            // Enforce the resolved backend pinned at enqueue time (no silent fallback mid-job)
            computeDevice = task.ResolvedBackend,
            outputFormat = EnumParsers.FormatOutputFormat(task.OutputFormat),
            colorDepth = task.ColorDepth,
            overrides
        };

        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(configPayload, JsonOpts), userCancelToken);

        var frameSpec = string.Join(',', task.PendingFrames);
        var psi = CreateSanitizedStartInfo(request.ExecutablePath, tempDir);
        psi.ArgumentList.Add("--background");
        psi.ArgumentList.Add("--factory-startup");
        psi.ArgumentList.Add("--disable-autoexec");
        psi.ArgumentList.Add(request.SceneAbsolutePath);
        psi.ArgumentList.Add("--python-exit-code");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("--python");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--render-frame");
        psi.ArgumentList.Add(frameSpec);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(configPath);

        var pendingSet = task.PendingFrames.ToHashSet();
        var publishedFrames = new HashSet<int>();
        var lastMeaningfulProgressTicks = DateTime.UtcNow.Ticks;
        var lastLogLine = string.Empty;
        var lastProgressEmitUtc = DateTime.MinValue;
        var stderrLines = new List<string>();
        var stallDetected = false;
        var timedOut = false;

        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(userCancelToken, hostShutdownToken);
        var effectiveTimeoutMinutes = ComputeEffectiveTaskTimeoutMinutes(
            _options.TaskTimeoutMinutes,
            _options.PerFrameTimeoutMinutes,
            task.PendingFrames.Count);
        if (effectiveTimeoutMinutes.HasValue)
        {
            executionCts.CancelAfter(TimeSpan.FromMinutes(effectiveTimeoutMinutes.Value));
        }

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

        await using var logWriter = new StreamWriter(
            new FileStream(request.LogFilePath, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, useAsync: true),
            Encoding.UTF8);

        using var stallWatchdogCts = CancellationTokenSource.CreateLinkedTokenSource(executionCts.Token);
        var stallWatchdogTask = _options.StallTimeoutMinutes > 0
            ? MonitorStallAsync(
                () => new DateTime(Interlocked.Read(ref lastMeaningfulProgressTicks), DateTimeKind.Utc),
                TimeSpan.FromMinutes(_options.StallTimeoutMinutes),
                () =>
                {
                    stallDetected = true;
                    proc.KillEntireTree();
                },
                stallWatchdogCts.Token)
            : Task.CompletedTask;

        using var logWriteLock = new SemaphoreSlim(1, 1);
        using var publishLock = new SemaphoreSlim(1, 1);
        var savedAwaitingPreview = new HashSet<int>();
        var publishedThisRun = 0;

        async Task TryPublishFrameAsync(int frameNumber)
        {
            if (!pendingSet.Contains(frameNumber))
            {
                return;
            }

            await publishLock.WaitAsync(CancellationToken.None);
            try
            {
                if (publishedFrames.Contains(frameNumber))
                {
                    savedAwaitingPreview.Remove(frameNumber);
                    return;
                }

                var expectedPath = Path.Combine(
                    request.AttemptDirectory,
                    FramePlanner.FormatFrameFileName(frameNumber, task.OutputFormat));

                if (!File.Exists(expectedPath))
                {
                    return;
                }

                var expectedPreview = Path.Combine(previewDir, $"preview_{frameNumber:D4}.png");
                var accepted = await onFrameRendered(
                    frameNumber,
                    expectedPath,
                    File.Exists(expectedPreview) ? expectedPreview : null,
                    CancellationToken.None);

                if (accepted)
                {
                    publishedFrames.Add(frameNumber);
                    savedAwaitingPreview.Remove(frameNumber);
                    publishedThisRun++;
                }
            }
            finally
            {
                publishLock.Release();
            }
        }

        async Task FlushSavedFramesOtherThanAsync(int? currentActiveFrame)
        {
            List<int> toFlush;
            await publishLock.WaitAsync(CancellationToken.None);
            try
            {
                toFlush = savedAwaitingPreview
                    .Where(f => (!currentActiveFrame.HasValue || f != currentActiveFrame.Value) && !publishedFrames.Contains(f))
                    .OrderBy(f => f)
                    .ToList();
            }
            finally
            {
                publishLock.Release();
            }

            foreach (var f in toFlush)
            {
                await TryPublishFrameAsync(f);
            }
        }

        async Task HandleLineAsync(string line, bool isError)
        {
            await logWriteLock.WaitAsync(CancellationToken.None);
            try
            {
                var prefix = isError ? "[ERR] " : "[OUT] ";
                await logWriter.WriteLineAsync($"{DateTime.UtcNow:HH:mm:ss} {prefix}{line}");
                await logWriter.FlushAsync(CancellationToken.None);

                if (isError && stderrLines.Count < 40)
                {
                    stderrLines.Add(line);
                }

                // Repeated identical lines must NOT reset the stall watchdog
                if (!string.Equals(line, lastLogLine, StringComparison.Ordinal) &&
                    BlenderOutputParser.IsMeaningfulProgressLine(line))
                {
                    Interlocked.Exchange(ref lastMeaningfulProgressTicks, DateTime.UtcNow.Ticks);
                }

                lastLogLine = line;
            }
            finally
            {
                logWriteLock.Release();
            }

            // Throttle raw log events to UI/SSE to avoid flooding
            await _progressReporter.PublishAsync(new JobLiveEventDto(
                LiveEventTypes.Log,
                task.JobId,
                task.TaskId,
                task.AttemptId,
                DateTime.UtcNow,
                LogLine: isError ? $"[ERR] {line}" : line), CancellationToken.None);

            if (isError)
            {
                return;
            }

            var sample = BlenderOutputParser.TryParseSample(line);
            if (sample is not null && pendingSet.Contains(sample.Frame))
            {
                await FlushSavedFramesOtherThanAsync(sample.Frame);

                var now = DateTime.UtcNow;
                if ((now - lastProgressEmitUtc).TotalMilliseconds >= 250 || sample.CurrentSample == sample.TotalSamples)
                {
                    lastProgressEmitUtc = now;
                    var inFlightFraction = (double)sample.CurrentSample / sample.TotalSamples;
                    var jobPercent = FramePlanner.CalculateJobProgress(
                        Domain.Enums.RenderJobStatus.Running,
                        task.TotalJobFrames,
                        task.AlreadyPublishedJobFrames + publishedThisRun,
                        inFlightFraction);

                    var remaining = Math.Max(0, task.TotalJobFrames - (task.AlreadyPublishedJobFrames + publishedThisRun));
                    var eta = _progressReporter.GetEstimatedRemainingSeconds(task.JobId, remaining);

                    await _progressReporter.PublishAsync(new JobLiveEventDto(
                        LiveEventTypes.Progress,
                        task.JobId,
                        task.TaskId,
                        task.AttemptId,
                        now,
                        FrameNumber: sample.Frame,
                        CurrentSample: sample.CurrentSample,
                        TotalSamples: sample.TotalSamples,
                        JobProgressPercent: jobPercent,
                        EstimatedRemainingSeconds: eta), CancellationToken.None);
                }
            }

            if (sample is null && TryParseFrameMarker(line, out var activeMarkerFrame))
            {
                await FlushSavedFramesOtherThanAsync(activeMarkerFrame);
            }

            var timeParsed = BlenderOutputParser.TryParseTime(line);
            if (timeParsed is not null)
            {
                _progressReporter.RecordFrameDuration(task.JobId, timeParsed.TotalSeconds);
            }

            // Signal 1: Explicit preview handler completion (after render_write) -> publish immediately with preview!
            if (TryParsePreviewFrame(line, out var readyFrame))
            {
                await TryPublishFrameAsync(readyFrame);
                return;
            }

            // Signal 2: Blender's own "Saved: '...\frame_XXXX.exr'" line -> record frame as ready on disk.
            // If render_write preview fires immediately afterward, Signal 1 publishes with preview;
            // otherwise, flush any earlier saved frames immediately and also publish this frame if preview isn't emitted shortly.
            var saved = BlenderOutputParser.TryParseSaved(line);
            if (saved is not null && TryExtractFrameNumberFromPath(saved.Path, out var savedFrame) && pendingSet.Contains(savedFrame))
            {
                await FlushSavedFramesOtherThanAsync(savedFrame);

                var expectedPreviewPath = Path.Combine(previewDir, $"preview_{savedFrame:D4}.png");
                if (File.Exists(expectedPreviewPath))
                {
                    await TryPublishFrameAsync(savedFrame);
                }
                else
                {
                    await publishLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (!publishedFrames.Contains(savedFrame))
                        {
                            savedAwaitingPreview.Add(savedFrame);
                        }
                    }
                    finally
                    {
                        publishLock.Release();
                    }
                }
            }
        }

        var stdoutReader = ReadStreamLinesAsync(proc.StandardOutput, l => HandleLineAsync(l, false), CancellationToken.None);
        var stderrReader = ReadStreamLinesAsync(proc.StandardError, l => HandleLineAsync(l, true), CancellationToken.None);

        try
        {
            await proc.WaitForExitAsync(executionCts.Token);
        }
        catch (OperationCanceledException)
        {
            if (!userCancelToken.IsCancellationRequested && !hostShutdownToken.IsCancellationRequested)
            {
                timedOut = true;
            }

            proc.KillEntireTree();
            try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
        }
        finally
        {
            await stallWatchdogCts.CancelAsync();
            try { await stallWatchdogTask; } catch { }
        }

        await Task.WhenAll(stdoutReader, stderrReader);

        string? deviceInfoJson = null;
        string? effectiveSettingsJson = null;
        if (File.Exists(resultPath))
        {
            try
            {
                var metaJson = await File.ReadAllTextAsync(resultPath, CancellationToken.None);
                var meta = JsonSerializer.Deserialize<ValidateResultPayload>(metaJson, JsonOpts);
                if (meta is not null)
                {
                    deviceInfoJson = JsonSerializer.Serialize(new
                    {
                        meta.ResolvedBackend,
                        meta.ActiveDevices,
                        meta.FallbackReason,
                        proc.UsedRestrictedToken
                    });
                    if (meta.EffectiveSettings is not null)
                    {
                        effectiveSettingsJson = JsonSerializer.Serialize(meta.EffectiveSettings);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "render_meta.json konnte nicht geparst werden.");
            }
        }

        if (userCancelToken.IsCancellationRequested)
        {
            return new RenderExecutionResult(
                false, true, false, proc.TryGetExitCode(), deviceInfoJson, effectiveSettingsJson,
                "Auftrag wurde vom Benutzer abgebrochen.", WasHostShutdown: false);
        }

        if (hostShutdownToken.IsCancellationRequested)
        {
            return new RenderExecutionResult(
                false, false, true, proc.TryGetExitCode(), deviceInfoJson, effectiveSettingsJson,
                "Blender-Prozess wegen regulärem Server-Shutdown beendet.", WasHostShutdown: true);
        }

        if (stallDetected)
        {
            return new RenderExecutionResult(
                false, false, true, proc.TryGetExitCode(), deviceInfoJson, effectiveSettingsJson,
                $"Blender zeigte {_options.StallTimeoutMinutes} Minuten lang keinen Fortschritt (Stall-Timeout).");
        }

        if (timedOut)
        {
            return new RenderExecutionResult(
                false, false, true, proc.TryGetExitCode(), deviceInfoJson, effectiveSettingsJson,
                $"Task überschritt die maximale Laufzeit von {effectiveTimeoutMinutes ?? _options.TaskTimeoutMinutes} Minuten.");
        }

        // Re-check all expected output files after process exit regardless of log parsing
        foreach (var expectedFrame in task.PendingFrames)
        {
            if (publishedFrames.Contains(expectedFrame))
            {
                continue;
            }

            var expectedPath = Path.Combine(
                request.AttemptDirectory,
                FramePlanner.FormatFrameFileName(expectedFrame, task.OutputFormat));

            if (!File.Exists(expectedPath))
            {
                continue;
            }

            var expectedPreview = Path.Combine(previewDir, $"preview_{expectedFrame:D4}.png");
            var accepted = await onFrameRendered(
                expectedFrame,
                expectedPath,
                File.Exists(expectedPreview) ? expectedPreview : null,
                CancellationToken.None);

            if (accepted)
            {
                publishedFrames.Add(expectedFrame);
            }
        }

        var exitCode = proc.TryGetExitCode();
        if (exitCode != 0)
        {
            var errSummary = stderrLines.Count > 0
                ? string.Join(" | ", stderrLines.TakeLast(5))
                : $"Blender wurde mit Exit-Code {exitCode} beendet.";

            // Script configuration/backend errors are non-transient; process crashes/OOM/signals are transient
            var isScriptError = stderrLines.Any(l => l.Contains("RenderServerScriptError:", StringComparison.Ordinal));
            return new RenderExecutionResult(
                false, false, !isScriptError, exitCode, deviceInfoJson, effectiveSettingsJson, errSummary);
        }

        var missingFrames = task.PendingFrames.Where(f => !publishedFrames.Contains(f)).ToList();
        if (missingFrames.Count > 0)
        {
            return new RenderExecutionResult(
                false, false, true, exitCode, deviceInfoJson, effectiveSettingsJson,
                $"Blender meldete Exit-Code 0, aber folgende Frames fehlen oder waren ungültig: {string.Join(", ", missingFrames)}.");
        }

        return new RenderExecutionResult(true, false, false, exitCode, deviceInfoJson, effectiveSettingsJson, null);
    }

    private static async Task ReadStreamLinesAsync(
        StreamReader reader,
        Func<string, Task> onLine,
        CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            await onLine(line);
        }
    }

    public static int? ComputeEffectiveTaskTimeoutMinutes(int taskTimeoutMinutes, int perFrameTimeoutMinutes, int pendingFrameCount)
    {
        if (taskTimeoutMinutes > 0)
        {
            return taskTimeoutMinutes;
        }

        if (perFrameTimeoutMinutes > 0)
        {
            var scaled = (long)perFrameTimeoutMinutes * Math.Max(1, pendingFrameCount);
            return (int)Math.Min(10080L, scaled);
        }

        return null;
    }

    private static async Task MonitorStallAsync(
        Func<DateTime> getLastProgressUtc,
        TimeSpan stallTimeout,
        Action onStall,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (DateTime.UtcNow - getLastProgressUtc() > stallTimeout)
            {
                onStall();
                return;
            }
        }
    }

    private static bool TryParseFrameMarker(string line, out int frameNumber)
    {
        frameNumber = 0;
        var idx = line.IndexOf("Fra:", StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        var pos = idx + 4;
        while (pos < line.Length && line[pos] == ' ')
        {
            pos++;
        }

        var start = pos;
        while (pos < line.Length && char.IsDigit(line[pos]))
        {
            pos++;
        }

        return pos > start &&
               int.TryParse(line.AsSpan(start, pos - start), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out frameNumber);
    }

    public static bool TryExtractFrameNumberFromPath(string path, out int frameNumber)
    {
        frameNumber = 0;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Trim().Replace('\\', '/');
        var fileName = Path.GetFileNameWithoutExtension(normalized);
        if (string.IsNullOrEmpty(fileName) || !fileName.StartsWith("frame_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var digits = fileName["frame_".Length..];
        return digits.Length > 0 && int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out frameNumber);
    }

    private static bool TryParsePreviewFrame(string line, out int frame)
    {
        frame = 0;
        if (!line.StartsWith("RenderServerPreview:", StringComparison.Ordinal) &&
            !line.StartsWith("RenderServerPreviewError:", StringComparison.Ordinal))
        {
            return false;
        }

        const string marker = "frame=";
        var idx = line.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        var start = idx + marker.Length;
        var end = start;
        while (end < line.Length && char.IsDigit(line[end]))
        {
            end++;
        }

        return end > start && int.TryParse(line.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture, out frame);
    }

    private static string? FindSceneRootDirectory(string sceneAbsolutePath)
    {
        var dir = Path.GetDirectoryName(sceneAbsolutePath);
        while (!string.IsNullOrEmpty(dir))
        {
            if (string.Equals(Path.GetFileName(dir), "scene", StringComparison.OrdinalIgnoreCase))
            {
                return dir;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return Path.GetDirectoryName(sceneAbsolutePath);
    }

    private static string ExtractMeaningfulError(string stderr, string stdout, int exitCode)
    {
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var scriptErr = lines.FirstOrDefault(l => l.Contains("RenderServerScriptError:", StringComparison.Ordinal));
            if (scriptErr is not null)
            {
                return scriptErr.Replace("RenderServerScriptError:", string.Empty, StringComparison.Ordinal).Trim();
            }

            return string.Join(" | ", lines.TakeLast(4));
        }

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" | ", lines.TakeLast(4));
        }

        return $"Blender-Prüflauf fehlgeschlagen (Exit-Code {exitCode}).";
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class ValidateResultPayload
    {
        public bool IsValid { get; set; }
        public string? Version { get; set; }
        public string? ResolvedBackend { get; set; }
        public string? FallbackReason { get; set; }
        public List<string>? ActiveDevices { get; set; }
        public EffectiveSettingsPayload? EffectiveSettings { get; set; }
        public List<string>? MissingAssets { get; set; }
    }

    private sealed class EffectiveSettingsPayload
    {
        public string? Engine { get; set; }
        public string? CyclesDevice { get; set; }
        public string? OutputFormat { get; set; }
        public string? ColorDepth { get; set; }
        public int Samples { get; set; }
        public bool UseDenoising { get; set; }
        public int ResolutionX { get; set; }
        public int ResolutionY { get; set; }
        public int ResolutionPercentage { get; set; }
        public int EffectiveWidth { get; set; }
        public int EffectiveHeight { get; set; }
    }
}
