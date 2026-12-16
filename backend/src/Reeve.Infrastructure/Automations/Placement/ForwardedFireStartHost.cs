using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Placement;

internal interface IForwardedFireRuns
{
    bool TryEnqueue(FireRunStart start, Action<WorkflowAdmissionDecision?> decided);
}

internal sealed partial class ForwardedFireStartHost(
    ReplicaEligibility eligibility,
    IWorkflowRunPlacement placement,
    IForwardedFireRuns runs,
    ILogger<ForwardedFireStartHost> logger)
{
    public async Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        ForwardedFireStart? forwarded;
        try
        {
            forwarded = JsonSerializer.Deserialize(payload, FireStartJson.Default.ForwardedFireStart);
        }
        catch (JsonException ex)
        {
            LogUnreadable(logger, ex);
            forwarded = null;
        }

        if (forwarded is null)
            return Declined(ForwardedStartDeclines.Unreadable);
        if (!eligibility.IsEligible)
            return Declined(ForwardedStartDeclines.Fenced);
        if (!placement.HostsAll(forwarded.Pools))
            return Declined(ForwardedStartDeclines.NotHost);

        var decided = new TaskCompletionSource<WorkflowAdmissionDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!runs.TryEnqueue(forwarded.ToStart(), decision => decided.TrySetResult(decision)))
            return Declined(ForwardedStartDeclines.QueueFull);

        var decision = await decided.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(
            ForwardedStartAnswer.DecidedAs(decision?.Kind.ToString()), FireStartJson.Default.ForwardedStartAnswer);
    }

    private static string Declined(string reason) =>
        JsonSerializer.Serialize(ForwardedStartAnswer.DeclinedBecause(reason), FireStartJson.Default.ForwardedStartAnswer);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A forwarded trigger run start could not be read on this replica; it was not started.")]
    private static partial void LogUnreadable(ILogger logger, Exception exception);
}

internal sealed class ForwardedFireStartRelayHandler(IReplicaRequestRelay relay, ForwardedFireStartHost host) : IHostedService, IDisposable
{
    private IDisposable? registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = relay.Handle(FireStartForwarding.Kind, host.HandleAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        registration?.Dispose();
        registration = null;
    }
}
