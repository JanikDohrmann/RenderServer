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
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Infrastructure.Services;

public sealed class NodeRegistryService(
    IDbContextFactory<RenderServerDbContext> dbFactory,
    ISecretStore secretStore,
    IOptions<MultiNodeOptions> multiNodeOptions,
    ILogger<NodeRegistryService> logger) : INodeRegistryService
{
    private readonly MultiNodeOptions _options = multiNodeOptions.Value;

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

        var result = new List<RenderNodeSummaryDto>(nodes.Count);
        foreach (var node in nodes)
        {
            var nodeAttempts = activeRenderAttempts.Where(a => a.NodeId == node.Id).ToList();
            var primaryAttempt = nodeAttempts.FirstOrDefault();
            var valCount = activeValidationCounts.GetValueOrDefault(node.Id, 0);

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
                node.DrainReason));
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
        var all = await ListNodesAsync(cancellationToken);
        return all.First(n => n.Id == nodeId);
    }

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
