using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerArmAlertsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-20T10:00:00Z");
    private const string MissingType = "acme.trigger";
    private readonly Guid _automationId = Guid.NewGuid();
    private readonly Guid _triggerId = Guid.NewGuid();
    private readonly InMemoryAlertStore _alerts = new();

    [Theory]
    [InlineData(TriggerArmFailureReason.Faulted, "the broker refused", "'acme.trigger': the broker refused")]
    [InlineData(TriggerArmFailureReason.TypeNotRegistered, null, "trigger type 'acme.trigger' does not exist")]
    public async Task The_alert_names_why_each_trigger_cannot_be_armed(TriggerArmFailureReason reason, string? error, string expected)
    {
        var applied = await Reconciler("Porch light").ReconcileAsync(
            [new UnarmedTrigger(_triggerId, _automationId, MissingType, new TriggerArmFailure(reason, error))],
            CancellationToken.None);

        applied.Should().BeTrue();
        OpenAlerts().Should().ContainSingle().Which.Payload.Message.Should().Contain($"({expected})");
    }

    [Fact]
    public async Task A_placeholder_in_the_automation_name_is_kept_as_written()
    {
        await Reconciler("{reasons} at {n}").ReconcileAsync(
            [new UnarmedTrigger(_triggerId, _automationId, MissingType,
                new TriggerArmFailure(TriggerArmFailureReason.Faulted, "the broker refused"))],
            CancellationToken.None);

        OpenAlerts().Should().ContainSingle().Which.Payload.Message.Should().StartWith("Automation '{reasons} at {n}': ");
    }

    private List<AlertRecord> OpenAlerts() =>
        _alerts.Rows.Where(row => row.Kind == TriggerArmAlerts.Kind && row.State == AlertState.Open).ToList();

    private TriggerArmAlerts Reconciler(string automationName)
    {
        var facts = Substitute.For<ITriggerArmAlertFacts>();
        facts.ReadAutomationNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, string> { [_automationId] = automationName });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new TriggerArmAlerts(facts, _alerts, _alerts, clock, NullLogger<TriggerArmAlerts>.Instance);
    }
}
