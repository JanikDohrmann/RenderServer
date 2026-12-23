using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.System;
using RenderServer.Domain.Enums;
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Infrastructure.Services;

public sealed class BlenderProfileCatalog(
    IDbContextFactory<RenderServerDbContext> dbFactory,
    IBlenderProfileResolver localResolver,
    IOptions<MultiNodeOptions> multiNodeOptions) : IBlenderProfileCatalog
{
    private readonly MultiNodeOptions _multiNodeOptions = multiNodeOptions.Value;

    public async Task<IReadOnlyList<BlenderProfileStatusDto>> GetAllProfilesAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, BlenderProfileStatusDto>(StringComparer.OrdinalIgnoreCase);

        if (_multiNodeOptions.EnableLocalRenderWorker)
        {
            var localProfiles = await localResolver.GetProfilesAsync(forceRefresh, cancellationToken);
            foreach (var p in localProfiles)
            {
                merged[p.Key] = p with { Source = "Local" };
            }
        }

        if (_multiNodeOptions.Enabled)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var onlineNodes = await db.Nodes
                .AsNoTracking()
                .Where(n => n.Connectivity == NodeConnectivity.Online && n.SchedulingMode == NodeSchedulingMode.Enabled)
                .ToListAsync(cancellationToken);

            foreach (var node in onlineNodes)
            {
                var caps = CapabilityMatcher.ParseCapabilities(node.CapabilitiesJson);
                foreach (var remoteProfile in caps.Profiles)
                {
                    if (string.IsNullOrWhiteSpace(remoteProfile.Key) || string.IsNullOrWhiteSpace(remoteProfile.DetectedVersion))
                    {
                        continue;
                    }

                    if (merged.TryGetValue(remoteProfile.Key, out var existing))
                    {
                        var backends = existing.AvailableBackends
                            .Concat(remoteProfile.AvailableBackends)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var devices = existing.Devices
                            .Concat(remoteProfile.Devices)
                            .DistinctBy(d => $"{d.Backend}:{d.Name}", StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var combinedSource = existing.Source.Contains("Local", StringComparison.OrdinalIgnoreCase)
                            ? "Local+Remote"
                            : "Remote";

                        merged[remoteProfile.Key] = existing with
                        {
                            IsAvailable = true,
                            DetectedVersion = existing.IsAvailable ? existing.DetectedVersion : remoteProfile.DetectedVersion,
                            AvailableBackends = backends,
                            Devices = devices,
                            ErrorMessage = null,
                            Source = combinedSource
                        };
                    }
                    else
                    {
                        merged[remoteProfile.Key] = new BlenderProfileStatusDto(
                            remoteProfile.Key,
                            string.IsNullOrWhiteSpace(remoteProfile.DisplayName) ? remoteProfile.Key : remoteProfile.DisplayName,
                            $"remote://{node.Name}",
                            IsAvailable: true,
                            remoteProfile.DetectedVersion,
                            remoteProfile.AvailableBackends,
                            remoteProfile.Devices,
                            ErrorMessage: null,
                            node.LastHeartbeatAtUtc,
                            Source: "Remote");
                    }
                }
            }
        }

        return merged.Values.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<BlenderProfileStatusDto?> GetProfileAsync(
        string profileKey,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profileKey))
        {
            return null;
        }

        var all = await GetAllProfilesAsync(forceRefresh, cancellationToken);
        return all.FirstOrDefault(p => string.Equals(p.Key, profileKey.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> HasLocalAvailableProfileAsync(string profileKey, CancellationToken cancellationToken = default)
    {
        if (!_multiNodeOptions.EnableLocalRenderWorker)
        {
            return false;
        }

        var local = await localResolver.GetProfileAsync(profileKey, forceRefresh: false, cancellationToken);
        return local is not null && local.IsAvailable;
    }

    public async Task<bool> CanLocalControllerValidateJobAsync(
        string profileKey,
        ComputeDevicePreference computeDevice,
        CancellationToken cancellationToken = default)
    {
        if (!_multiNodeOptions.EnableLocalRenderWorker)
        {
            return false;
        }

        var local = await localResolver.GetProfileAsync(profileKey, forceRefresh: false, cancellationToken);
        if (local is null || !local.IsAvailable || string.IsNullOrWhiteSpace(local.DetectedVersion))
        {
            return false;
        }

        return CapabilityMatcher.MatchesBackendForValidation(local.AvailableBackends, computeDevice);
    }

    public async Task<(bool HasAnyExecutionCapacity, int LocalAvailableCount, int OnlineEnabledNodeCount)> GetExecutionCapacityAsync(
        CancellationToken cancellationToken = default)
    {
        var localAvailable = 0;
        if (_multiNodeOptions.EnableLocalRenderWorker)
        {
            var localProfiles = await localResolver.GetProfilesAsync(forceRefresh: false, cancellationToken);
            localAvailable = localProfiles.Count(p => p.IsAvailable);
        }

        var remoteOnlineEnabled = 0;
        if (_multiNodeOptions.Enabled)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var nodes = await db.Nodes
                .AsNoTracking()
                .Where(n => n.Connectivity == NodeConnectivity.Online && n.SchedulingMode == NodeSchedulingMode.Enabled)
                .ToListAsync(cancellationToken);

            remoteOnlineEnabled = nodes.Count(n =>
                CapabilityMatcher.ParseCapabilities(n.CapabilitiesJson).Profiles
                    .Any(p => !string.IsNullOrWhiteSpace(p.DetectedVersion)));
        }

        return (localAvailable > 0 || remoteOnlineEnabled > 0, localAvailable, remoteOnlineEnabled);
    }
}
