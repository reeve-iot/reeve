using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Helpers;

internal sealed partial class GrainHelperValues(
    IBackendCluster cluster, InfrastructureDeviceStateFeed feed, ILogger<GrainHelperValues> logger) : ILiveHelperValues
{
    public async Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAsync(
        IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
    {
        var answers = await Task.WhenAll(helperIds.Distinct().Select(async id => (Id: id, Answer: (HelperAnswer?)await Grain(id).ReadAsync())))
            .WaitAsync(cancellationToken);
        return Readings(answers);
    }

    public async Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAnsweringAsync(
        IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
    {
        var answers = await Task.WhenAll(helperIds.Distinct().Select(async id => (Id: id, Answer: await TryReadAsync(id))))
            .WaitAsync(cancellationToken);
        return Readings(answers);
    }

    public Task<HelperAnswer> SetAsync(Guid helperId, string valueJson, CancellationToken cancellationToken) =>
        AnnouncedAsync(helperId, Grain(helperId).SetAsync(valueJson)).WaitAsync(cancellationToken);

    public Task<HelperAnswer> IncrementAsync(Guid helperId, long delta, CancellationToken cancellationToken) =>
        AnnouncedAsync(helperId, Grain(helperId).IncrementAsync(delta)).WaitAsync(cancellationToken);

    public Task ResetAsync(IReadOnlyCollection<Guid> helperIds) =>
        Task.WhenAll(helperIds.Select(id => Grain(id).ResetAsync()));

    public Task AttachAsync(Guid helperId, Guid executionId, long waitSequence) =>
        Grain(helperId).AttachAsync(executionId, waitSequence);

    public Task DetachAsync(Guid helperId, Guid executionId, long waitSequence) =>
        Grain(helperId).DetachAsync(executionId, waitSequence);

    private async Task<HelperAnswer> AnnouncedAsync(Guid helperId, Task<HelperAnswer> call)
    {
        var answer = await call;
        if (answer is HelperAnswer.Held { Unannounced: { } change })
        {
            await change.TryPublishAsync(feed, helperId, lateReportAtUtc: null, logger);
        }

        return answer;
    }

    private static Dictionary<Guid, HelperReading> Readings(IEnumerable<(Guid Id, HelperAnswer? Answer)> answers)
    {
        var readings = new Dictionary<Guid, HelperReading>();
        foreach (var (id, answer) in answers)
        {
            if (answer is HelperAnswer.Held held)
            {
                readings[id] = held.Reading;
            }
        }

        return readings;
    }

    private async Task<HelperAnswer?> TryReadAsync(Guid helperId)
    {
        try
        {
            return await Grain(helperId).ReadAsync();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogNotAnswering(logger, exception, helperId);
            return null;
        }
    }

    private IHelperGrain Grain(Guid helperId) => cluster.Grains.GetGrain<IHelperGrain>(helperId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The grain of helper {HelperId} did not answer; its stored value is listed.")]
    private static partial void LogNotAnswering(ILogger logger, Exception exception, Guid helperId);
}
