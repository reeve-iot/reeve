using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerWarnedStartTests : PluginInstanceManagerExitTestBase
{
    private const string Floor = "requires host >= 8.5.0; running host is 8.4.1.";
    private readonly string _database = "warned_start_" + Guid.NewGuid().ToString("N");
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();

    public PluginInstanceManagerWarnedStartTests() =>
        _rows.LoadForStartAsync(_instanceId, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceRow(TypeId, true, 1));

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        services.AddScoped(_ => _audit);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static StubFactory FailingToStart() => new()
    {
        Plugin = new StubPlugin { StartThrows = new MissingMethodException("Method not found: 'Reeve.PluginAbstractions.IPluginHostServices.Devices'.") },
    };

    [Fact]
    public async Task A_start_that_fails_after_a_compatibility_warning_is_reported_as_a_host_upgrade()
    {
        _enforcer = new FixedEnforcer(CompatibilityDecision.Warned, Floor);
        var manager = NewManager(FailingToStart());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        PluginEntry.Refused.IsCuredByHostUpgrade(failed.Reason).Should().BeTrue(failed.Reason);
        failed.Reason.Should().Contain(Floor).And.Contain("Method not found");
        manager.GetHostUpgradeRequired(_instanceId).Should().Be(failed.Reason);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Fact]
    public async Task A_start_that_fails_with_no_compatibility_warning_keeps_its_own_reason()
    {
        var manager = NewManager(FailingToStart());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().StartWith("Method not found");
        manager.GetHostUpgradeRequired(_instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_blocked_instance_the_recovery_sweep_retries_is_audited_once_for_one_reason()
    {
        _enforcer = new FixedEnforcer(CompatibilityDecision.Blocked, Floor);
        _rows.LoadEnabledAsync(Arg.Any<CancellationToken>()).Returns(new List<(Guid Id, string PluginTypeId)> { (_instanceId, TypeId) });
        var manager = NewManager(new StubFactory());
        _records.MarkBootFinished();

        for (var sweep = 0; sweep < 2; sweep++)
        {
            (await manager.RecoverEnabledInstancesAsync(default)).Should().Be(1);
            await manager.SettledAsync(_instanceId);
        }

        await _audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.compatibility.blocked"), Arg.Any<CancellationToken>());
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Fact]
    public async Task A_warned_start_that_succeeds_needs_no_remedy()
    {
        _enforcer = new FixedEnforcer(CompatibilityDecision.Warned, Floor);
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        manager.GetHostUpgradeRequired(_instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_reload_above_the_floor_runs_under_warn()
    {
        var enforcer = new FixedEnforcer(CompatibilityDecision.Allowed, Floor);
        _enforcer = enforcer;
        var manager = NewManager(new StubFactory());
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        var before = manager.GetPluginIncarnation(_instanceId);
        enforcer.Decision = CompatibilityDecision.Warned;

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.GetPluginIncarnation(_instanceId).Should().NotBe(before);
        manager.GetHostUpgradeRequired(_instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_reload_above_the_floor_is_refused_under_enforce_and_the_old_instance_keeps_running()
    {
        var enforcer = new FixedEnforcer(CompatibilityDecision.Allowed, Floor);
        _enforcer = enforcer;
        var manager = NewManager(new StubFactory());
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        var before = manager.GetPluginIncarnation(_instanceId);
        enforcer.Decision = CompatibilityDecision.Blocked;

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().StartWith("incompatible_host_version").And.Contain(Floor);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.GetPluginIncarnation(_instanceId).Should().Be(before);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Running);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        manager.GetHostUpgradeRequired(_instanceId).Should().Be(failed.Reason);
    }

    [Fact]
    public async Task A_start_above_the_floor_under_enforce_asks_for_a_host_upgrade()
    {
        _enforcer = new FixedEnforcer(CompatibilityDecision.Blocked, Floor);
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().StartWith("incompatible_host_version");
        var outcome = ActivationOutcome.Ran(Registered, [new ActivationCall(CallKind.Start, new FaultSubject.Instance(_instanceId), failed)], hostFailure: null, stopping: false);
        ActivationRemedyFunction.Classify(outcome, ActivationLane.Native, bootOnlyPartsPending: false).Remedy
            .Should().Be(ActivationRemedy.UpgradeHost);
    }
}
