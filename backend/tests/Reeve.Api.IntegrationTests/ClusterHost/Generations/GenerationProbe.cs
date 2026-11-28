using System.Collections.Concurrent;
using System.Collections.Frozen;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Api.IntegrationTests.ClusterHost.Generations;

public sealed record GenerationProbeState(FrozenSet<string> Keys);

public sealed class GenerationProbeReconciler(ReconcileDbContextFactory factory) : IReconciler
{
    public const string Type = "generation_probe";

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(context);
        var keys = await db.Database
            .SqlQueryRaw<string>("SELECT aggregate_key AS \"Value\" FROM reeve_cluster.change_log WHERE aggregate_type = 'generation_probe' AND aggregate_key IS NOT NULL")
            .ToListAsync(cancellationToken);
        return new ReconcileResult(new GenerationProbeState(keys.ToFrozenSet()));
    }
}

public sealed class GenerationProbeGate
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> entered = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> released = new();

    public Task Entered(string name) => Source(entered, name).Task;

    public void MarkEntered(string name) => Source(entered, name).TrySetResult();

    public void Release(string name) => Source(released, name).TrySetResult();

    public Task WaitReleased(string name) => Source(released, name).Task;

    private static TaskCompletionSource Source(ConcurrentDictionary<string, TaskCompletionSource> map, string name) =>
        map.GetOrAdd(name, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

[ApiController]
[AllowAnonymous]
[Route("test-cluster/generation")]
public sealed class GenerationProbeController(IConfigView<GenerationProbeState> view, GenerationProbeGate gate) : ControllerBase
{
    [HttpGet("{name}")]
    public async Task<IActionResult> Get(string name, CancellationToken cancellationToken)
    {
        var first = view.TryGet();
        gate.MarkEntered(name);
        await gate.WaitReleased(name).WaitAsync(cancellationToken);
        var second = view.TryGet();
        return Ok(new
        {
            served = first is not null && second is not null,
            sameObject = ReferenceEquals(first, second),
            firstKeys = first?.Keys.ToArray() ?? [],
            secondKeys = second?.Keys.ToArray() ?? [],
        });
    }
}

internal static class GenerationProbe
{
    public static readonly TimeSpan Wait = FencedReplica.Wait;

    public static Action<IServiceCollection> Registrations(GenerationProbeGate gate) => services =>
    {
        services.AddSingleton<IReconciler, GenerationProbeReconciler>();
        services.AddConfigView<GenerationProbeState>(GenerationProbeReconciler.Type);
        services.AddSingleton(gate);
        services.AddControllers().AddApplicationPart(typeof(GenerationProbeController).Assembly);
    };

    public static async Task AppendAndAcknowledgeAsync(IServiceProvider host, string key)
    {
        await using var scope = host.CreateAsyncScope();
        var changeLog = scope.ServiceProvider.GetRequiredService<IChangeLog>();
        var ack = scope.ServiceProvider.GetRequiredService<IChangeAck>();
        var connectionString = host.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase");
        long seq;
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            seq = await changeLog.AppendAsync(transaction, [new ChangeEntry(GenerationProbeReconciler.Type, key)]);
            await transaction.CommitAsync();
        }

        using var bound = new CancellationTokenSource(Wait);
        var outcome = await ack.WaitAppliedAsync(seq, bound.Token);
        if (outcome is not AckOutcome.Acknowledged)
        {
            throw new InvalidOperationException($"The write was not acknowledged: {outcome}.");
        }
    }

    public static async Task WaitUntilCurrentHoldsAsync(IServiceProvider replica, string key)
    {
        var generations = replica.GetRequiredService<IClusterGenerations>();
        using var bound = new CancellationTokenSource(Wait);
        while (generations.Current?.Get<GenerationProbeState>(GenerationProbeReconciler.Type).Keys.Contains(key) != true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }
}
