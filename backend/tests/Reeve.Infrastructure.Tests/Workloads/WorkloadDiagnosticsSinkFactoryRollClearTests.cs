using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Repairs;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Workloads.Abstractions;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadDiagnosticsSinkFactoryRollClearTests
{
    [Fact]
    public async Task A_roll_alert_raised_through_the_sink_is_resolved_by_ClearRollAsync()
    {
        var store = new InMemoryAlertStore();
        var services = new ServiceCollection();
        services.AddSingleton<IAlertRegistry>(store);
        services.AddSingleton<IAlertLookup>(store);
        services.AddSingleton<IOpenAlertReader>(store);
        services.AddSingleton(Substitute.For<IAuditWriter>());
        await using var provider = services.BuildServiceProvider();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        var factory = new WorkloadDiagnosticsSinkFactory(provider.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLoggerFactory.Instance, Substitute.For<ISystemAlertBus>());
        var instanceId = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        const string code = "workload.matter.module_swap_incomplete";

        await factory.Create(instanceId).RaiseAsync(new WorkloadDiagnostic
        {
            Code = code,
            Severity = WorkloadDiagnosticSeverity.Warning,
            Message = "The roll is waiting.",
            Metadata = new Dictionary<string, object?> { ["intentId"] = intentId.ToString("D") },
        });
        store.Rows.Should().ContainSingle().Which.State.Should().Be(AlertState.Open);

        await factory.ClearRollAsync(instanceId, code, intentId, default);

        store.Rows.Should().ContainSingle().Which.State.Should().Be(AlertState.Resolved);
    }
}
