using System.Collections.Concurrent;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadCommandStoreFake : IWorkloadCommandStore
{
    private readonly ConcurrentDictionary<Guid, WorkloadCommand> _rows = new();

    private readonly ConcurrentDictionary<Guid, byte> _unreadable = new();

    public IReadOnlyCollection<WorkloadCommand> Rows => _rows.Values.Select(r => r.WithPayloads(r.PayloadJson, r.ResponseJson)).ToList();

    public Action<WorkloadCommand>? BeforeNextUpdate { get => _beforeNextUpdate; set => _beforeNextUpdate = value; }
    private Action<WorkloadCommand>? _beforeNextUpdate;

    public Action? AfterNextCompletedRead { get => _afterNextCompletedRead; set => _afterNextCompletedRead = value; }
    private Action? _afterNextCompletedRead;

    private int _reads;

    public Func<DateTimeOffset> DatabaseNow { get; set; } = () => DateTimeOffset.UtcNow;

    public int Reads => Volatile.Read(ref _reads);

    public void MarkUnreadable(Guid commandId) => _unreadable[commandId] = 0;

    public Task CreateAsync(WorkloadCommand command, CancellationToken cancellationToken = default)
    {
        _rows[command.Id] = command.WithPayloads(command.PayloadJson, command.ResponseJson);
        return Task.CompletedTask;
    }

    public Task<WorkloadCommand?> GetAsync(Guid commandId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _reads);
        var read = _rows.TryGetValue(commandId, out var c) ? Read(c) : null;
        if (read is { IsCompleted: true })
        {
            Interlocked.Exchange(ref _afterNextCompletedRead, null)?.Invoke();
        }

        return Task.FromResult<WorkloadCommand?>(read);
    }

    public Task<WorkloadCommand?> GetByCorrelationAsync(Guid instanceId, Guid correlationId, CancellationToken cancellationToken = default)
        => Task.FromResult(_rows.Values.FirstOrDefault(r => r.InstanceId == instanceId && r.CorrelationId == correlationId) is { } c
            ? Read(c)
            : null);

    public Task<PendingWorkloadCommands> GetPendingForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var pending = _rows.Values.Where(r => r.InstanceId == instanceId && r.State == WorkloadCommandState.Pending)
            .OrderBy(r => r.CreatedAtUtc).ToList();
        return Task.FromResult(new PendingWorkloadCommands(
            pending.Where(r => !_unreadable.ContainsKey(r.Id)).Select(Read).ToList(),
            pending.Where(r => _unreadable.ContainsKey(r.Id)).Select(r => r.WithPayloads(null, null)).ToList()));
    }

    private WorkloadCommand Read(WorkloadCommand row)
        => row.IsCompleted && _unreadable.ContainsKey(row.Id)
            ? row.WithUnreadableContent("The command response could not be read.", row.RespondedAtUtc ?? row.CreatedAtUtc)
            : row.WithPayloads(row.PayloadJson, row.ResponseJson);

    private readonly object _claimGate = new();

    public Task<int> ExpireOverdueAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        lock (_claimGate)
        {
            var nowUtc = DatabaseNow();
            var overdue = _rows.Values.Where(r => r.InstanceId == instanceId && r.State == WorkloadCommandState.Pending
                                                  && r.DeliverByUtc is { } by && by <= nowUtc).ToList();
            foreach (var row in overdue)
            {
                row.TimeOut(nowUtc);
            }

            return Task.FromResult(overdue.Count);
        }
    }

    public Task<int> FailSentToSessionAsync(Guid instanceId, Guid sessionId, string error, string errorCode, DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_claimGate)
        {
            var sent = _rows.Values.Where(r => r.InstanceId == instanceId && r.State == WorkloadCommandState.Delivered
                                               && r.SentToSessionId == sessionId).ToList();
            foreach (var row in sent)
            {
                row.Fail(error, nowUtc, errorCode);
            }

            return Task.FromResult(sent.Count);
        }
    }

    public Task<bool> TryClaimForDeliveryAsync(Guid commandId, CancellationToken cancellationToken = default)
    {
        lock (_claimGate)
        {
            var nowUtc = DatabaseNow();
            if (_rows.TryGetValue(commandId, out var row) && row.State == WorkloadCommandState.Pending
                && (row.DeliverByUtc is not { } by || by > nowUtc))
            {
                row.MarkDelivered();
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    public Task<bool> MarkSentAsync(Guid commandId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        lock (_claimGate)
        {
            if (_rows.TryGetValue(commandId, out var row) && row.SentToSessionId is null)
            {
                row.MarkSentTo(sessionId);
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    public Task<bool> TryMarkDeliveryFailedAsync(Guid commandId, string error, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
    {
        lock (_claimGate)
        {
            if (_rows.TryGetValue(commandId, out var row) && row.State == WorkloadCommandState.Delivered)
            {
                row.Fail(error, nowUtc);
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    public Task<bool> UpdateAsync(WorkloadCommand command, CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _beforeNextUpdate, null)?.Invoke(command);
        lock (_claimGate)
        {
            if (!_rows.TryGetValue(command.Id, out var row) || row.IsCompleted)
            {
                return Task.FromResult(false);
            }

            _rows[command.Id] = command.WithPayloads(null, command.ResponseJson);
            return Task.FromResult(true);
        }
    }

    public Task ScrubAsync(Guid commandId, CancellationToken cancellationToken = default)
    {
        lock (_claimGate)
        {
            if (_rows.TryGetValue(commandId, out var row) && row.IsCompleted)
            {
                _rows[commandId] = row.WithPayloads(null, null);
            }
        }

        return Task.CompletedTask;
    }

    public Task<int> DeleteStaleAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
    {
        var toRemove = _rows.Values
            .Where(r => (r.RespondedAtUtc ?? r.CreatedAtUtc) < cutoffUtc)
            .Select(r => r.Id)
            .ToList();
        foreach (var id in toRemove)
        {
            _rows.TryRemove(id, out _);
        }

        return Task.FromResult(toRemove.Count);
    }
}
