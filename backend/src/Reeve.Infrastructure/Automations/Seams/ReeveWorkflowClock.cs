using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class ReeveWorkflowClock(ISystemClock clock) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => clock.UtcNow;
}
