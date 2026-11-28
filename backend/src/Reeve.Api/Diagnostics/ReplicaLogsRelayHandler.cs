using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Api.Logging;
using Reeve.Api.Controllers;
using Reeve.Contracts;

namespace Reeve.Api.Diagnostics;

public sealed class ReplicaLogsRelayHandler(IReplicaRequestRelay relay, IRecoveryReplicaIdentity recoveryIdentity, StartupLogBuffer logBuffer) : IHostedService, IDisposable
{
    public const string Kind = "system.replica.logs";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private IDisposable? registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = relay.Handle(Kind, HandleAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = JsonSerializer.Deserialize<Request>(payload, JsonOptions);
        if (request is null || !ReplicaIds.IsSelf(request.ReplicaId, recoveryIdentity))
            throw new InvalidOperationException("The log request does not name this replica.");
        var count = Math.Clamp(request.Count, 0, 500);
        var lines = logBuffer.GetRecent(count, out var truncated)
            .Select(entry => new RecoveryLogEntry(entry.TimestampUtc, entry.Level, entry.Message, entry.Exception))
            .ToArray();
        return Task.FromResult(JsonSerializer.Serialize(new SystemReplicaLogsResponse(request.ReplicaId, lines, truncated), JsonOptions));
    }

    public void Dispose() => registration?.Dispose();

    private sealed record Request(string ReplicaId, int Count);
}
