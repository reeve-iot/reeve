using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Api.Hubs;

[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadLogStreamHub : Hub
{
    public const string Route = "/hubs/workload-logs";

    private const int DefaultTailLines = 200;

    private const int MaxTailLines = 5000;

    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    private readonly IWorkloadInstanceRepository repository;
    private readonly IWorkloadProviderRegistry providerRegistry;
    private readonly ILogger<WorkloadLogStreamHub> logger;

    public WorkloadLogStreamHub(
        IWorkloadInstanceRepository repository,
        IWorkloadProviderRegistry providerRegistry,
        ILogger<WorkloadLogStreamHub> logger)
    {
        this.repository = repository;
        this.providerRegistry = providerRegistry;
        this.logger = logger;
    }

    public IAsyncEnumerable<WorkloadLogLineDto> StreamLogs(
        string instanceId,
        int? tailLines,
        CancellationToken cancellationToken)
        => StreamInstanceLogsAsync(instanceId, replica: null, tailLines, cancellationToken);

    public IAsyncEnumerable<WorkloadLogLineDto> StreamReplicaLogs(
        string instanceId,
        string replica,
        int? tailLines,
        CancellationToken cancellationToken)
        => StreamInstanceLogsAsync(instanceId, string.IsNullOrEmpty(replica) ? null : replica, tailLines, cancellationToken);

    private async IAsyncEnumerable<WorkloadLogLineDto> StreamInstanceLogsAsync(
        string instanceId,
        string? replica,
        int? tailLines,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Context.UserIdentifier is null)
        {
            throw new HubException("Unauthorized.");
        }

        if (!Guid.TryParse(instanceId, out var id))
        {
            throw new HubException("Invalid workload instance id.");
        }

        var instance = await repository.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            throw new HubException("Workload instance not found.");
        }

        var provider = instance.Provider is { } p ? providerRegistry.TryResolve(p) : null;
        if (provider is null)
        {
            yield break;
        }

        var tail = Math.Clamp(tailLines ?? DefaultTailLines, 1, MaxTailLines);

        await foreach (var line in StreamProviderLogsAsync(
                provider, WorkloadRef.FromInstance(instance), replica, tail, DefaultPollInterval, logger, cancellationToken)
            .ConfigureAwait(false))
        {
            yield return line;
        }
    }

    internal static async IAsyncEnumerable<WorkloadLogLineDto> StreamProviderLogsAsync(
        IWorkloadProvider provider,
        WorkloadRef reference,
        string? replica,
        int tailLines,
        TimeSpan pollInterval,
        ILogger logger,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        WorkloadLogLine? lastShown = null;

        var first = await provider
            .GetRecentLogsAsync(reference, tailLines + 1, previousContainer: false, replica, cancellationToken)
            .ConfigureAwait(false);
        foreach (var line in WorkloadLogTail.LinesAfter(first.Lines, lastShown, tailLines).Lines)
        {
            lastShown = line;
            yield return ToDto(line);
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            WorkloadLogs? next = null;
            var faulted = false;
            try
            {
                await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
                next = await provider
                    .GetRecentLogsAsync(reference, tailLines + 1, previousContainer: false, replica, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Workload log tail poll failed for {WorkloadRef}; skipping this poll and continuing the stream.",
                    reference);
                faulted = true;
            }

            if (faulted)
            {
                continue;
            }

            if (next is null)
            {
                yield break;
            }

            foreach (var line in WorkloadLogTail.LinesAfter(next.Lines, lastShown, tailLines).Lines)
            {
                if (!line.IsGapMarker)
                {
                    lastShown = line;
                }

                yield return ToDto(line);
            }
        }
    }

    private static WorkloadLogLineDto ToDto(WorkloadLogLine line) => new()
    {
        Text = line.Text,
        AtUtc = line.AtUtc,
        IsRestartMarker = line.IsRestartMarker,
        IsGapMarker = line.IsGapMarker,
    };
}
