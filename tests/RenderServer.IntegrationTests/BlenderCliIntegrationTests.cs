using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Application.Services;
using RenderServer.Contracts.Jobs;
using RenderServer.Domain.Enums;
using RenderServer.Execution.Blender;
using RenderServer.Execution.Storage;
using RenderServer.Infrastructure.Security;
using RenderServer.Infrastructure.Storage;

namespace RenderServer.IntegrationTests;

public sealed class BlenderCliIntegrationTests : IDisposable
{
    private const string DefaultBlender53Exe = @"C:\Program Files\Blender Foundation\Blender 5.3\blender.exe";
    private readonly string _tempDir;

    public BlenderCliIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RenderServer_BlenderCliTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task RealBlender53_Probe_CancelDoesNotPoisonCache_OddResolutionRounding_And_OpenExrWithPreview()
    {
        var envExe = Environment.GetEnvironmentVariable("BLENDER_TEST_EXE");
        var blenderExe = !string.IsNullOrWhiteSpace(envExe) ? envExe : DefaultBlender53Exe;
        if (!File.Exists(blenderExe))
        {
            return;
        }

        var expectedVersionPrefix = Environment.GetEnvironmentVariable("BLENDER_TEST_VERSION_PREFIX");
        if (string.IsNullOrWhiteSpace(expectedVersionPrefix) && string.IsNullOrWhiteSpace(envExe))
        {
            expectedVersionPrefix = "5.3";
        }

        var isWindows = OperatingSystem.IsWindows();
        var blenderOptions = Options.Create(new BlenderOptions
        {
            DefaultProfile = "5.3",
            Profiles = new Dictionary<string, BlenderProfileConfig>
            {
                ["5.3"] = new() { DisplayName = "Blender Test", ExecutablePath = blenderExe }
            },
            ValidationTimeoutMinutes = 3,
            TaskTimeoutMinutes = 5,
            StallTimeoutMinutes = 2,
            UseRestrictedToken = isWindows,
            RequireWindowsJobObject = isWindows
        });

        var secretStore = new FileSecretStore(Options.Create(new SecurityOptions
        {
            SecretsFilePath = Path.Combine(_tempDir, "secrets", "auth.json")
        }));

        using var resolver = new BlenderProfileResolver(blenderOptions, secretStore, NullLogger<BlenderProfileResolver>.Instance);

        // 1. First probe succeeds
        var profile = await resolver.GetProfileAsync("5.3", forceRefresh: true);
        Assert.NotNull(profile);
        Assert.True(profile.IsAvailable, profile.ErrorMessage);
        Assert.False(string.IsNullOrWhiteSpace(profile.DetectedVersion));
        if (!string.IsNullOrWhiteSpace(expectedVersionPrefix))
        {
            Assert.Contains(expectedVersionPrefix, profile.DetectedVersion ?? string.Empty);
        }

        Assert.Contains("CPU", profile.AvailableBackends);

        // 2. Cancelled force-refresh MUST throw OperationCanceledException and NOT poison the cached profile!
        using (var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => resolver.GetProfileAsync("5.3", forceRefresh: true, cancelCts.Token));
        }

        var cachedAfterCancel = await resolver.GetProfileAsync("5.3", forceRefresh: false);
        Assert.NotNull(cachedAfterCancel);
        Assert.True(cachedAfterCancel.IsAvailable);

        // Save default startup scene to a real .blend file using Blender CLI
        var sceneDir = Path.Combine(_tempDir, "scene");
        Directory.CreateDirectory(sceneDir);
        var scenePath = Path.Combine(sceneDir, "default_cube.blend");

        var saveScript = Path.Combine(_tempDir, "make_scene.py");
        await File.WriteAllTextAsync(saveScript, $"import bpy\nbpy.ops.wm.save_as_mainfile(filepath=r'{scenePath}')\n");

        var savePsi = BlenderProcessRunner.CreateSanitizedStartInfo(blenderExe, _tempDir);
        savePsi.ArgumentList.Add("--background");
        savePsi.ArgumentList.Add("--factory-startup");
        savePsi.ArgumentList.Add("--python-exit-code");
        savePsi.ArgumentList.Add("1");
        savePsi.ArgumentList.Add("--python");
        savePsi.ArgumentList.Add(saveScript);

        using (var p = Process.Start(savePsi)!)
        {
            await p.WaitForExitAsync();
            Assert.Equal(0, p.ExitCode);
        }

        var reporter = new RenderProgressReporter();
        var runner = new BlenderProcessRunner(blenderOptions, secretStore, reporter, NullLogger<BlenderProcessRunner>.Instance);

        // 3. Validate 131x131 @ 50%: Blender produces 65x65 (integer floor), NOT 66x66!
        var oddOverrides = new RenderOverridesDto(Samples: 2, UseDenoising: false, ResolutionX: 131, ResolutionY: 131, ResolutionPercentage: 50);
        var valRes = await runner.ValidateSceneAsync(new BlenderValidationRequest(
            Guid.NewGuid(),
            blenderExe,
            scenePath,
            Path.Combine(_tempDir, "val"),
            ComputeDevicePreference.Cpu,
            RenderOutputFormat.OpenExr,
            16,
            oddOverrides),
            CancellationToken.None);

        Assert.True(valRes.IsValid, valRes.ErrorMessage);
        Assert.Equal("CPU", valRes.ResolvedBackend);
        Assert.Equal(65, valRes.SceneWidth);
        Assert.Equal(65, valRes.SceneHeight);

        // 4. Render frames 1 and 3 at 131x131@50% as 16-bit OPEN_EXR and verify 65x65 EXR + color-managed PNG preview!
        var attemptDir = Path.Combine(_tempDir, "attempt_exr");
        var logPath = Path.Combine(_tempDir, "attempt_exr.log");
        var renderedFrames = new List<(int Frame, string Path, string? Preview)>();

        var task = new ClaimedRenderTask(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "RealBlenderExrOddResTest",
            "5.3",
            profile.DetectedVersion!,
            ComputeDevicePreference.Cpu,
            "CPU",
            RenderOutputFormat.OpenExr,
            16,
            System.Text.Json.JsonSerializer.Serialize(oddOverrides),
            "job",
            "default_cube.blend",
            [1, 3],
            2,
            0,
            valRes.SceneWidth,
            valRes.SceneHeight);

        var execRes = await runner.ExecuteTaskAsync(
            new RenderExecutionRequest(task, blenderExe, scenePath, attemptDir, logPath),
            async (frame, filePath, previewPath, ct) =>
            {
                var exrHeader = await ImageHeaderInspector.InspectAsync(filePath, RenderOutputFormat.OpenExr, ct);
                if (!exrHeader.IsValid || exrHeader.Width != 65 || exrHeader.Height != 65)
                {
                    return false;
                }

                renderedFrames.Add((frame, filePath, previewPath));
                return true;
            },
            CancellationToken.None,
            CancellationToken.None);

        Assert.True(execRes.Succeeded, execRes.ErrorMessage);
        if (isWindows)
        {
            Assert.Contains("UsedRestrictedToken\":true", execRes.DeviceInfoJson ?? string.Empty);
        }

        Assert.Equal(2, renderedFrames.Count);

        foreach (var (frame, filePath, previewPath) in renderedFrames)
        {
            var exrHeader = await ImageHeaderInspector.InspectAsync(filePath, RenderOutputFormat.OpenExr);
            Assert.True(exrHeader.IsValid, $"EXR frame {frame} invalid: {exrHeader.ErrorMessage}");
            Assert.Equal(65, exrHeader.Width);
            Assert.Equal(65, exrHeader.Height);

            Assert.NotNull(previewPath);
            var previewHeader = await ImageHeaderInspector.InspectAsync(previewPath!, RenderOutputFormat.Png);
            Assert.True(previewHeader.IsValid, $"PNG preview for EXR frame {frame} invalid: {previewHeader.ErrorMessage}");
        }
    }
}
