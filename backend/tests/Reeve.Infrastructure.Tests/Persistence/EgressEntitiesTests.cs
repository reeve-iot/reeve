using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class EgressEntitiesTests
{
    [Fact]
    public void BlockedEgressEvent_RecordOccurrence_increments_count_and_advances_last_seen()
    {
        var first = DateTimeOffset.UtcNow;

        var ev = new BlockedEgressEvent(
            Guid.NewGuid(),
            host: "169.254.169.254",
            port: 80,
            scheme: "http",
            resolvedIp: "169.254.169.254",
            reason: "BlockedPrivateIp",
            subsystem: "core:webhook",
            pluginTypeId: null,
            pluginInstanceId: null,
            workflowExecutionId: null,
            actorUserId: null,
            firstSeenUtc: first,
            lastSeenUtc: first,
            occurrenceCount: 1);

        var later = first.AddSeconds(30);
        var latestRun = Guid.NewGuid();
        ev.RecordOccurrence(later, latestRun);

        ev.OccurrenceCount.Should().Be(2);
        ev.LastSeenUtc.Should().Be(later);
        ev.FirstSeenUtc.Should().Be(first);
        ev.WorkflowExecutionId.Should().Be(latestRun);
    }

    [Fact]
    public void BlockedEgressEvent_RecordOccurrence_with_older_timestamp_bumps_count_without_regressing_last_seen()
    {
        var first = DateTimeOffset.UtcNow;
        var lastSeen = first.AddMinutes(5);
        var latestRun = Guid.NewGuid();

        var ev = new BlockedEgressEvent(
            Guid.NewGuid(),
            host: "169.254.169.254",
            port: 80,
            scheme: "http",
            resolvedIp: "169.254.169.254",
            reason: "BlockedPrivateIp",
            subsystem: "core:webhook",
            pluginTypeId: null,
            pluginInstanceId: null,
            workflowExecutionId: latestRun,
            actorUserId: null,
            firstSeenUtc: first,
            lastSeenUtc: lastSeen,
            occurrenceCount: 3);

        var older = lastSeen.AddMinutes(-1);
        ev.RecordOccurrence(older, Guid.NewGuid());

        ev.OccurrenceCount.Should().Be(4);
        ev.LastSeenUtc.Should().Be(lastSeen, "an older occurrence must not regress the last-seen watermark");
        ev.WorkflowExecutionId.Should().Be(latestRun);
        ev.FirstSeenUtc.Should().Be(first);
    }
}
