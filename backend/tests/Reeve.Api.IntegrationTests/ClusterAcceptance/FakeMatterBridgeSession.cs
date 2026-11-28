using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class FakeMatterBridgeSession(IServiceProvider host) : IMatterBridgeSessionChannel
{
    private static readonly Guid SessionId = Guid.NewGuid();
    private readonly ConcurrentQueue<int> removed = new();
    private Hold? hold;

    public static void Install(IServiceCollection services)
    {
        services.AddSingleton<FakeMatterBridgeSession>();
        services.AddSingleton<IMatterBridgeSessionChannel>(sp => sp.GetRequiredService<FakeMatterBridgeSession>());
    }

    public static FakeMatterBridgeSession Of(IServiceProvider host) => host.GetRequiredService<FakeMatterBridgeSession>();

    public IReadOnlyList<int> Removed => [.. removed];

    public Task HoldNextRemove()
    {
        var next = new Hold(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref hold, next);
        return next.Entered.Task;
    }

    private sealed record Hold(TaskCompletionSource Entered);

    public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Guid?>(SessionId);

    public async ValueTask<bool> SendCommandAsync(SessionEnvelope command, CancellationToken cancellationToken = default)
    {
        if (MatterBridgeSessionFrames.TryReadCommissioningRequest(command) is not
            { IsSuccess: true, Payload: { Action: "remove-fabric", FabricIndex: int index } })
        {
            return true;
        }

        removed.Enqueue(index);
        if (Interlocked.Exchange(ref hold, null) is { } held)
        {
            held.Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        await host.GetRequiredService<IMatterBridgeSessionInbound>().IngestDataAsync(
            MatterBridgeSessionFrames.CreateFabricListData(new MatterBridgeFabricList([])), cancellationToken);
        return true;
    }
}
