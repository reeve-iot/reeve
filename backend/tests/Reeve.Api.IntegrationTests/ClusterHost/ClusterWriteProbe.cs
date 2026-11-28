using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterHost;

public sealed class ClusterWriteProbe
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> entered = new();
    private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Gate => gate.Task;

    public Task Entered(string name) => EnteredSource(name).Task;

    public void MarkEntered(string name) => EnteredSource(name).TrySetResult();

    public void Release() => gate.TrySetResult();

    private TaskCompletionSource EnteredSource(string name) =>
        entered.GetOrAdd(name, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

[ApiController]
[AllowAnonymous]
[Route("test-cluster")]
public sealed class ClusterWriteProbeController(ClusterWriteProbe probe, IChangeLog changeLog, IConfiguration configuration) : ControllerBase
{
    [HttpPost("write/{name}")]
    public async Task<IActionResult> Write(string name, [FromQuery] int commitsBeforeGate, CancellationToken cancellationToken)
    {
        for (var i = 0; i < commitsBeforeGate; i++)
        {
            await CommitOneAsync(cancellationToken);
        }

        probe.MarkEntered(name);
        await probe.Gate.WaitAsync(cancellationToken);
        await CommitOneAsync(cancellationToken);
        return Ok();
    }

    private async Task CommitOneAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("PrimaryDatabase"));
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await changeLog.AppendAsync(transaction, [new ChangeEntry("probe", "k")], cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
