using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class InMemoryPluginRollTurnsTests : PluginRollTurnsContract
{
    private readonly InMemoryPluginRollTurns _turns = new(Lease, Budget, MaxHold);

    protected override IPluginRollTurns Turns => _turns;

    protected override Task AgeAsync(string type, TimeSpan by)
    {
        _turns.Advance(by);
        return Task.CompletedTask;
    }

    protected override Task PlantFaultWithoutSequenceAsync(string type, string key)
    {
        _turns.PlantFaultWithoutSequence(type, key);
        return Task.CompletedTask;
    }
}
