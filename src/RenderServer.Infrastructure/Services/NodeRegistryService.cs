using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.Nodes;
using RenderServer.Domain.Entities;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Domain.Scheduling;
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Infrastructure.Services;

public sealed class NodeRegistryService(
    IDbContextFactory<RenderServerDbContext> dbFactory,
    ISecretStore secretStore,
    IOptions<MultiNodeOptions> multiNodeOptions,
    IOptions<BlenderOptions> blenderOptions,
    IBlenderProfileResolver localProfileResolver,
    INodeTaskCoordinator nodeTaskCoordinator,
    ILogger<NodeRegistryService> logger) : INodeRegistryService
{
    private readonly MultiNodeOptions _options = multiNodeOptions.Value;
    private readonly BlenderOptions _blenderOptions = blenderOptions.Value;

    public async Task<CreateNodeTokenResponse> CreateNodeTokenAsync(
        string nodeName,
        int maxConcurrentTasks = 1,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (nodeName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new DomainValidationException("Der Node-Name darf nicht leer sein.");
        }

        if (trimmed.Length > 200)
        {
            throw new DomainValidationException("Der Node-Name darf höchstens 200 Zeichen lang sein.");
        }

        var slots = Math.Clamp(maxConcurrentTasks, 1, 16);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var duplicate = await db.Nodes.AnyAsync(n => n.Name == trimmed, cancellationToken);
        if (duplicate)
        {
            throw new DomainConflictException($"Ein Render-Node mit dem Namen '{trimmed}' existiert bereits.");
        }

        var nodeId = Guid.NewGuid();
        var (tokenId, plaintext) = await secretStore.CreateNodeTokenAsync(nodeId, trimmed, cancellationToken);
        var now = DateTime.UtcNow;

        var node = new RenderNode
        {
            Id = nodeId,
            Name = trimmed,
            HostName = string.Empty,
            OperatingSystem = string.Empty,
            AgentVersion = string.Empty,
            Connectivity = NodeConnectivity.Offline,
            SchedulingMode = NodeSchedulingMode.Enabled,
            MaxConcurrentTasks = slots,
            CapabilitiesJson = JsonSerializer.Serialize(new NodeCapabilitiesDto([], [])),
            TagsJson = "[]",
            TokenId = tokenId,
            RegisteredAtUtc = now,
            LastHeartbeatAtUtc = now
        };

        db.Nodes.Add(node);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Neuen Render-Node '{NodeName}' ({NodeId}) mit TokenId '{TokenId}' angelegt.", trimmed, nodeId, tokenId);
        return new CreateNodeTokenResponse(nodeId, trimmed, tokenId, plaintext);
    }

    public async Task<CreateNodeTokenResponse> RotateNodeTokenAsync(Guid nodeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken)
            ?? throw new DomainNotFoundException($"Render-Node '{nodeId}' wurde nicht gefunden.");

        var oldTokenId = node.TokenId;
        var (newTokenId, plaintext) = await secretStore.CreateNodeTokenAsync(node.Id, node.Name, cancellationToken);
        node.TokenId = newTokenId;
        await db.SaveChangesAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(oldTokenId))
        {
            await secretStore.RevokeNodeTokenAsync(oldTokenId, cancellationToken);
        }

        logger.LogInformation("Node-Token für '{NodeName}' ({NodeId}) rotiert (neu: '{TokenId}').", node.Name, node.Id, newTokenId);
        return new CreateNodeTokenResponse(node.Id, node.Name, newTokenId, plaintext);
    }

    public async Task<RegisterNodeResponse> RegisterNodeAsync(
        Guid authenticatedNodeId,
        RegisterNodeRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == authenticatedNodeId, cancellationToken)
            ?? throw new DomainNotFoundException($"Render-Node '{authenticatedNodeId}' wurde nicht gefunden.");

        var now = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(request.HostName))
        {
            node.HostName = request.HostName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.OperatingSystem))
        {
            node.OperatingSystem = request.OperatingSystem.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.AgentVersion))
        {
            node.AgentVersion = request.AgentVersion.Trim();
        }

        if (request.MaxConcurrentTasks >= 1)
        {
            node.MaxConcurrentTasks = Math.Clamp(request.MaxConcurrentTasks, 1, 16);
        }

        var caps = request.Capabilities ?? new NodeCapabilitiesDto([], []);
        node.CapabilitiesJson = JsonSerializer.Serialize(caps);
        node.TagsJson = JsonSerializer.Serialize(caps.Tags ?? []);

        // Connectivity becomes Online on registration, while SchedulingMode (Enabled/Draining/Disabled)
        // is strictly preserved across node restarts!
        node.Connectivity = NodeConnectivity.Online;
        node.LastHeartbeatAtUtc = now;

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Render-Node '{NodeName}' ({NodeId}) registriert (OS={Os}, Slots={Slots}, Profiles={Profiles}, Mode={Mode}).",
            node.Name,
            node.Id,
            node.OperatingSystem,
            node.MaxConcurrentTasks,
            caps.Profiles.Count,
            node.SchedulingMode);

        return new RegisterNodeResponse(
            node.Id,
            node.Name,
            node.Connectivity.ToString(),
            node.SchedulingMode.ToString(),
            _options.HeartbeatIntervalSeconds,
            _options.LeaseDurationSeconds,
            _options.SelfFenceSafetyMarginSeconds);
    }

    public async Task<NodeIdleHeartbeatResponse> RecordIdleHeartbeatAsync(
        Guid authenticatedNodeId,
        NodeIdleHeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == authenticatedNodeId, cancellationToken)
            ?? throw new DomainNotFoundException($"Render-Node '{authenticatedNodeId}' wurde nicht gefunden.");

        var now = DateTime.UtcNow;
        node.Connectivity = NodeConnectivity.Online;
        node.LastHeartbeatAtUtc = now;
        await db.SaveChangesAsync(cancellationToken);

        return new NodeIdleHeartbeatResponse(
            node.Id,
            node.Connectivity.ToString(),
            node.SchedulingMode.ToString(),
            now,
            _options.HeartbeatIntervalSeconds,
            _options.LeaseDurationSeconds,
            _options.SelfFenceSafetyMarginSeconds);
    }

    public async Task<IReadOnlyList<RenderNodeSummaryDto>> ListNodesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var nodes = await db.Nodes
            .AsNoTracking()
            .OrderBy(n => n.Name)
            .ToListAsync(cancellationToken);

        var activeRenderAttempts = await db.Attempts
            .AsNoTracking()
            .Include(a => a.Task)
            .ThenInclude(t => t!.Job)
            .Where(a => a.NodeId != null && a.Status == RenderAttemptStatus.Running)
            .ToListAsync(cancellationToken);

        var activeValidationCounts = await db.ValidationAttempts
            .AsNoTracking()
            .Where(v => v.NodeId != null && v.Status == RenderAttemptStatus.Running)
            .GroupBy(v => v.NodeId!.Value)
            .Select(g => new { NodeId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.NodeId, x => x.Count, cancellationToken);

        var now = DateTime.UtcNow;
        var result = new List<RenderNodeSummaryDto>(nodes.Count);
        foreach (var node in nodes)
        {
            var nodeAttempts = activeRenderAttempts.Where(a => a.NodeId == node.Id).ToList();
            var primaryAttempt = nodeAttempts.FirstOrDefault();
            var valCount = activeValidationCounts.GetValueOrDefault(node.Id, 0);
            var schedule = WorkerScheduleEvaluator.ParseJson(node.ScheduleJson);
            var eval = WorkerScheduleEvaluator.Evaluate(
                node.SchedulingMode,
                schedule,
                now,
                isOnline: node.Connectivity == NodeConnectivity.Online);

            result.Add(new RenderNodeSummaryDto(
                node.Id,
                node.Name,
                node.HostName,
                node.OperatingSystem,
                node.AgentVersion,
                node.Connectivity.ToString(),
                node.SchedulingMode.ToString(),
                node.MaxConcurrentTasks,
                nodeAttempts.Count,
                valCount,
                primaryAttempt?.Task?.Job?.Name,
                primaryAttempt?.Task?.CurrentFrame,
                CapabilityMatcher.ParseCapabilities(node.CapabilitiesJson),
                node.TokenId,
                node.RegisteredAtUtc,
                node.LastHeartbeatAtUtc,
                node.DrainReason,
                MapScheduleToDto(schedule),
                MapEvalToDto(eval)));
        }

        return result;
    }

    public async Task<RenderNodeSummaryDto> UpdateSchedulingModeAsync(
        Guid nodeId,
        NodeSchedulingMode mode,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken)
            ?? throw new DomainNotFoundException($"Render-Node '{nodeId}' wurde nicht gefunden.");

        node.SchedulingMode = mode;
        node.DrainReason = mode == NodeSchedulingMode.Enabled ? null : reason?.Trim();
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("SchedulingMode von Render-Node '{NodeName}' ({NodeId}) auf {Mode} gesetzt.", node.Name, node.Id, mode);
        await nodeTaskCoordinator.EnforceWorkerSchedulesAndHardStopsAsync(cancellationToken);

        var all = await ListNodesAsync(cancellationToken);
        return all.First(n => n.Id == nodeId);
    }

    public async Task<RenderNodeSummaryDto> UpdateNodeScheduleAsync(
        Guid nodeId,
        UpdateWorkerScheduleRequest request,
        CancellationToken cancellationToken = default)
    {
        var scheduleConfig = ParseAndValidateScheduleRequest(request);
        var serialized = WorkerScheduleEvaluator.SerializeJson(scheduleConfig);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken)
            ?? throw new DomainNotFoundException($"Render-Node '{nodeId}' wurde nicht gefunden.");

        node.ScheduleJson = serialized;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Zeitplan für Render-Node '{NodeName}' ({NodeId}) aktualisiert (Enabled={Enabled}, Cutoff={Cutoff}, Windows={Count}).",
            node.Name, node.Id, scheduleConfig.Enabled, scheduleConfig.CutoffPolicy, scheduleConfig.Windows.Count);

        await nodeTaskCoordinator.EnforceWorkerSchedulesAndHardStopsAsync(cancellationToken);

        var all = await ListNodesAsync(cancellationToken);
        return all.First(n => n.Id == nodeId);
    }

    public async Task<LocalWorkerStatusDto> GetLocalWorkerStatusAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.LocalWorkerSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == LocalWorkerSettings.SingletonId, cancellationToken);

        var mode = settings?.SchedulingMode ?? NodeSchedulingMode.Enabled;
        var drainReason = settings?.DrainReason;
        var schedule = WorkerScheduleEvaluator.ParseJson(settings?.ScheduleJson);
        var updatedAt = settings?.UpdatedAtUtc ?? DateTime.UtcNow;

        var localRenderAttempts = await db.Attempts
            .AsNoTracking()
            .Include(a => a.Task)
            .ThenInclude(t => t!.Job)
            .Where(a => a.NodeId == null && a.Status == RenderAttemptStatus.Running)
            .ToListAsync(cancellationToken);

        var localValCount = await db.ValidationAttempts
            .AsNoTracking()
            .CountAsync(v => v.NodeId == null && v.Status == RenderAttemptStatus.Running, cancellationToken);

        var localProfiles = _options.EnableLocalRenderWorker
            ? await localProfileResolver.GetProfilesAsync(forceRefresh: false, cancellationToken)
            : [];

        var capProfiles = localProfiles
            .Where(p => p.IsAvailable && !string.IsNullOrWhiteSpace(p.DetectedVersion))
            .Select(p => new NodeProfileCapabilityDto(p.Key, p.DisplayName, p.DetectedVersion, p.AvailableBackends, p.Devices))
            .ToList();

        var now = DateTime.UtcNow;
        var eval = _options.EnableLocalRenderWorker
            ? WorkerScheduleEvaluator.Evaluate(mode, schedule, now, isOnline: true)
            : new WorkerScheduleEvaluation(false, "Disabled", "Per Konfiguration deaktiviert (Controller-Only)", null);

        var primary = localRenderAttempts.FirstOrDefault();

        return new LocalWorkerStatusDto(
            ConfiguredEnabled: _options.EnableLocalRenderWorker,
            SchedulingMode: mode.ToString(),
            DrainReason: drainReason,
            MaxConcurrentTasks: Math.Max(1, _blenderOptions.MaxConcurrentTasks),
            ActiveRenderAttempts: localRenderAttempts.Count,
            ActiveValidationAttempts: localValCount,
            CurrentJobName: primary?.Task?.Job?.Name,
            CurrentFrame: primary?.Task?.CurrentFrame,
            Profiles: capProfiles,
            Schedule: MapScheduleToDto(schedule),
            ScheduleStatus: MapEvalToDto(eval),
            UpdatedAtUtc: updatedAt);
    }

    public async Task<LocalWorkerStatusDto> UpdateLocalWorkerSchedulingModeAsync(
        NodeSchedulingMode mode,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.LocalWorkerSettings
            .FirstOrDefaultAsync(s => s.Id == LocalWorkerSettings.SingletonId, cancellationToken);

        var now = DateTime.UtcNow;
        if (settings is null)
        {
            settings = new LocalWorkerSettings
            {
                Id = LocalWorkerSettings.SingletonId,
                SchedulingMode = mode,
                DrainReason = mode == NodeSchedulingMode.Enabled ? null : reason?.Trim(),
                UpdatedAtUtc = now
            };
            db.LocalWorkerSettings.Add(settings);
        }
        else
        {
            settings.SchedulingMode = mode;
            settings.DrainReason = mode == NodeSchedulingMode.Enabled ? null : reason?.Trim();
            settings.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("SchedulingMode des lokalen Controller-Workers auf {Mode} gesetzt.", mode);
        await nodeTaskCoordinator.EnforceWorkerSchedulesAndHardStopsAsync(cancellationToken);

        return await GetLocalWorkerStatusAsync(cancellationToken);
    }

    public async Task<LocalWorkerStatusDto> UpdateLocalWorkerScheduleAsync(
        UpdateWorkerScheduleRequest request,
        CancellationToken cancellationToken = default)
    {
        var scheduleConfig = ParseAndValidateScheduleRequest(request);
        var serialized = WorkerScheduleEvaluator.SerializeJson(scheduleConfig);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.LocalWorkerSettings
            .FirstOrDefaultAsync(s => s.Id == LocalWorkerSettings.SingletonId, cancellationToken);

        var now = DateTime.UtcNow;
        if (settings is null)
        {
            settings = new LocalWorkerSettings
            {
                Id = LocalWorkerSettings.SingletonId,
                SchedulingMode = NodeSchedulingMode.Enabled,
                ScheduleJson = serialized,
                UpdatedAtUtc = now
            };
            db.LocalWorkerSettings.Add(settings);
        }
        else
        {
            settings.ScheduleJson = serialized;
            settings.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Zeitplan des lokalen Controller-Workers aktualisiert (Enabled={Enabled}, Cutoff={Cutoff}, Windows={Count}).",
            scheduleConfig.Enabled, scheduleConfig.CutoffPolicy, scheduleConfig.Windows.Count);

        await nodeTaskCoordinator.EnforceWorkerSchedulesAndHardStopsAsync(cancellationToken);

        return await GetLocalWorkerStatusAsync(cancellationToken);
    }

    private static WorkerScheduleConfig ParseAndValidateScheduleRequest(UpdateWorkerScheduleRequest request)
    {
        var cutoff = ScheduleCutoffPolicy.SoftStop;
        if (!string.IsNullOrWhiteSpace(request.CutoffPolicy))
        {
            if (!Enum.TryParse<ScheduleCutoffPolicy>(request.CutoffPolicy.Trim(), ignoreCase: true, out cutoff))
            {
                throw new DomainValidationException($"Ungültige CutoffPolicy '{request.CutoffPolicy}' (erlaubt: SoftStop, HardStop).");
            }
        }

        var windows = (request.Windows ?? [])
            .Select(w => new ScheduleWindowConfig(w.DaysOfWeek ?? [], w.StartTime ?? string.Empty, w.EndTime ?? string.Empty))
            .ToList();

        var cfg = new WorkerScheduleConfig(
            request.Enabled,
            string.IsNullOrWhiteSpace(request.TimeZoneId) ? TimeZoneInfo.Local.Id : request.TimeZoneId.Trim(),
            cutoff,
            windows);

        return WorkerScheduleEvaluator.ValidateAndNormalize(cfg);
    }

    private static WorkerScheduleDto MapScheduleToDto(WorkerScheduleConfig cfg) =>
        new(
            cfg.Enabled,
            cfg.TimeZoneId,
            cfg.CutoffPolicy.ToString(),
            cfg.Windows.Select(w => new ScheduleWindowDto(w.DaysOfWeek, w.StartTime, w.EndTime)).ToList());

    private static WorkerScheduleEvaluationDto MapEvalToDto(WorkerScheduleEvaluation eval) =>
        new(eval.IsAllowedNow, eval.EffectiveStatus, eval.Summary, eval.NextTransitionUtc);

    public async Task DeleteNodeAsync(Guid nodeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken)
            ?? throw new DomainNotFoundException($"Render-Node '{nodeId}' wurde nicht gefunden.");

        var hasActiveAttempts =
            await db.Attempts.AnyAsync(a => a.NodeId == nodeId && a.Status == RenderAttemptStatus.Running, cancellationToken) ||
            await db.ValidationAttempts.AnyAsync(v => v.NodeId == nodeId && v.Status == RenderAttemptStatus.Running, cancellationToken);

        if (hasActiveAttempts)
        {
            throw new DomainConflictException(
                $"Render-Node '{node.Name}' hat noch aktive laufende Tasks. Bitte zuerst auf Draining/Disabled setzen und laufende Tasks abwarten.");
        }

        var tokenId = node.TokenId;
        db.Nodes.Remove(node);
        await db.SaveChangesAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(tokenId))
        {
            await secretStore.RevokeNodeTokenAsync(tokenId, cancellationToken);
        }

        logger.LogInformation("Render-Node '{NodeName}' ({NodeId}) gelöscht und Token widerrufen.", node.Name, node.Id);
    }
}
