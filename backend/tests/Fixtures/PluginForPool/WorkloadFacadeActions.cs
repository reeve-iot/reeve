using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class WorkloadFacadeActions : IFixtureFacadeActions
{
    public IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; } = new Dictionary<string, FixtureFacadeAction>
    {
        ["workloads.send"] = context => Run(context, async (request, token) =>
            await Sender(context).SendAdapterCommandAsync(request.WorkloadId, request.ToCommand(), token)),
        ["workloads.send-await"] = context => Run(context, async (request, token) =>
            await Sender(context).SendAdapterCommandAndAwaitAsync(request.WorkloadId, request.ToCommand(), TimeSpan.FromMilliseconds(request.TimeoutMs), token)),
        ["workloads.ownership"] = context => Run(context, async (request, token) =>
            await Sender(context).GetSessionOwnershipAsync(request.WorkloadId, token)),
        ["workloads.endpoint"] = context => Run(context, async (request, token) =>
            new EndpointResult(await context.Host.TryGet<IWorkloadEndpointResolver>()!.TryResolveWorkloadHostAsync(request.WorkloadId, token))),
        ["workloads.has"] = context => Task.FromResult<object?>(new Held(
            context.Host.TryGet<IWorkloadCommandSender>() is not null,
            context.Host.TryGet<IWorkloadObservationView>() is not null,
            context.Host.TryGet<IWorkloadEndpointResolver>() is not null)),
        ["observation.freshness"] = context => Run(context, async (request, token) =>
            await View(context).GetFreshnessAsync(request.Instance, token)),
        ["observation.catch-up"] = context => Run(context, async (request, token) =>
            await View(context).CatchUpAsync(request.Instance, TimeSpan.FromMilliseconds(request.TimeoutMs), token)),
        ["observation.checkpoint"] = context => Run(context, async (request, token) =>
        {
            await View(context).RequestCheckpointAsync(request.Instance, token);
            return "requested";
        }),
    };

    private static IWorkloadCommandSender Sender(FacadeContext context) => context.Host.TryGet<IWorkloadCommandSender>()!;

    private static IWorkloadObservationView View(FacadeContext context) => context.Host.TryGet<IWorkloadObservationView>()!;

    private static async Task<object?> Run(FacadeContext context, Func<WorkloadArg, CancellationToken, Task<object?>> call)
    {
        var request = context.ArgJson<WorkloadArg>();
        if (!request.Background)
        {
            return await call(request, context.Token);
        }

        var probe = context.Config["probe"];
        context.Background.Start(async token =>
        {
            try
            {
                var result = await call(request, token);
                File.AppendAllText(probe, "facade-result:" + JsonSerializer.Serialize(result, JsonSerializerOptions.Web) + Environment.NewLine);
            }
            catch (Exception exception)
            {
                File.AppendAllText(probe, "facade-error:" + JsonSerializer.Serialize(new { type = exception.GetType().Name, message = exception.Message }, JsonSerializerOptions.Web) + Environment.NewLine);
            }
            finally
            {
                File.AppendAllText(probe, "background-done" + Environment.NewLine);
            }
        });
        return "scheduled";
    }

    private sealed record WorkloadArg(
        string WorkloadId,
        string Kind,
        Guid Correlation,
        string? Payload,
        bool Oversize,
        long TimeoutMs,
        Guid Instance,
        bool Background,
        DateTimeOffset? ExpiresAt = null)
    {
        public AdapterCommand ToCommand() => new(Kind, Correlation, Oversize ? new string('x', 2 * 1024 * 1024) : Payload, ExpiresAt);
    }

    private sealed record EndpointResult(string? Host);

    private sealed record Held(bool Sender, bool View, bool Resolver);
}
