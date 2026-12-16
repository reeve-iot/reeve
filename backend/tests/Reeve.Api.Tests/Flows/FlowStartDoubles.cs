using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.Tests.Flows;

internal sealed class StartsHere : IFlowStartPlacement
{
    public static readonly StartsHere Instance = new();

    private static readonly Task<FlowStartPlacement> Here = Task.FromResult<FlowStartPlacement>(new FlowStartPlacement.Here());

    public Task<FlowStartPlacement> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken) => Here;

    public Task<FlowStartPlacement> ForInstanceTypeAsync(Guid instanceId, CancellationToken cancellationToken) => Here;

    public Task<FlowStartPlacement> ForRunningInstanceAsync(Guid instanceId, CancellationToken cancellationToken) => Here;

    public Task<FlowStartPlacement> ForRepairAsync(Guid alertId, CancellationToken cancellationToken) => Here;
}

internal static class FlowRouters
{
    public static FlowSubmitRouter Plain() =>
        new(Substitute.For<IReplicaRequestRelay>(), Substitute.For<IOwnerRouter>(), new ReplicaEligibility(), Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()), NullLogger<FlowSubmitRouter>.Instance);
}

internal sealed class PlacesAt(FlowStartPlacement answer) : IFlowStartPlacement
{
    public List<string> Asked { get; } = [];

    private Task<FlowStartPlacement> Answer(string method)
    {
        Asked.Add(method);
        return Task.FromResult(answer);
    }

    public Task<FlowStartPlacement> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken) => Answer(nameof(ForTypeAsync));

    public Task<FlowStartPlacement> ForInstanceTypeAsync(Guid instanceId, CancellationToken cancellationToken) => Answer(nameof(ForInstanceTypeAsync));

    public Task<FlowStartPlacement> ForRunningInstanceAsync(Guid instanceId, CancellationToken cancellationToken) => Answer(nameof(ForRunningInstanceAsync));

    public Task<FlowStartPlacement> ForRepairAsync(Guid alertId, CancellationToken cancellationToken) => Answer(nameof(ForRepairAsync));
}
