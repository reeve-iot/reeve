using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Applications;
using Reeve.Domain.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Infrastructure.Tests.Plugins.Operations;

public sealed class PluginUpkeepConsentsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 8, 5, 0, TimeSpan.Zero);

    private readonly SettableConfigView<UpkeepState> upkeep = new();
    private readonly SettableConfigView<OpenAlertState> openAlerts = new();
    private readonly FakeTimeProvider time = new(Now);
    private readonly IWorkloadConsentEnforcer enforcer = Substitute.For<IWorkloadConsentEnforcer>();
    private readonly IApplicationConsentEnforcer applicationEnforcer = Substitute.For<IApplicationConsentEnforcer>();
    private readonly ServiceProvider services;
    private readonly PluginUpkeepConsents consents;

    public PluginUpkeepConsentsTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase($"upkeep-consents-{Guid.NewGuid()}").Options;
        services = new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(options))
            .AddSingleton(enforcer)
            .AddSingleton(applicationEnforcer)
            .BuildServiceProvider();
        consents = new PluginUpkeepConsents(
            services.GetRequiredService<IServiceScopeFactory>(), upkeep, openAlerts, time, NullLogger<PluginUpkeepConsents>.Instance);
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task Each_ended_update_is_enforced_once_even_one_that_lands_after_a_newer_one_was_seen()
    {
        var seen = await EndedAsync("acme.agent", minutesAgo: 1);
        var landedLater = await EndedAsync("acme.other", minutesAgo: 2);
        upkeep.Set(UpkeepStates.Of(endedUpdates: [seen]));

        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        upkeep.Set(UpkeepStates.Of(endedUpdates: [seen, landedLater]));
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await enforcer.Received(1).EnforceModuleAsync("acme.agent", Arg.Any<CancellationToken>());
        await enforcer.Received(1).EnforceModuleAsync("acme.other", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_that_the_state_still_holds_after_its_hour_is_not_enforced_again()
    {
        upkeep.Set(UpkeepStates.Of(endedUpdates: [await EndedAsync("acme.agent", minutesAgo: 1)]));
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromHours(1));
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await enforcer.Received(1).EnforceModuleAsync("acme.agent", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Held_consents_are_retried_only_while_an_unchecked_consent_is_open()
    {
        var other = Diagnostic("other.code");
        var held = Diagnostic(PluginIssueAlerts.WorkloadConsentUncheckedCode);
        await consents.RetryHeldAsync(TestContext.Current.CancellationToken);
        openAlerts.Set(AlertStates.Open([other]));
        await consents.RetryHeldAsync(TestContext.Current.CancellationToken);
        openAlerts.Set(new OpenAlertState([new OpenAlert(held, true, AlertState.Resolved)], null, 0));
        await consents.RetryHeldAsync(TestContext.Current.CancellationToken);
        await enforcer.DidNotReceiveWithAnyArgs().RetryHeldAsync(default);

        openAlerts.Set(AlertStates.Open([other, held]));
        await consents.RetryHeldAsync(TestContext.Current.CancellationToken);

        await enforcer.Received(1).RetryHeldAsync(Arg.Any<CancellationToken>());
    }

    private static OpenAlertRef Diagnostic(string code) =>
        new(code, "workload.diagnostic", new Dictionary<string, string> { ["code"] = code }, null);

    [Fact]
    public async Task A_failed_enforcement_is_tried_again_at_the_next_pass()
    {
        var ended = await EndedAsync("acme.agent", minutesAgo: 1);
        upkeep.Set(UpkeepStates.Of(endedUpdates: [ended]));
        enforcer.EnforceModuleAsync("acme.agent", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("database hiccup")), Task.CompletedTask);

        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await enforcer.Received(2).EnforceModuleAsync("acme.agent", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_application_is_evaluated_once_after_its_update_ended()
    {
        var ended = await ApplicationEndedAsync();
        upkeep.Set(UpkeepStates.Of(endedUpdates: [ended]));
        applicationEnforcer.TryEnforceAsync(Arg.Any<WorkloadApplication>(), Arg.Any<CancellationToken>()).Returns(true);

        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await applicationEnforcer.Received(1).TryEnforceAsync(
            Arg.Is<WorkloadApplication>(application => application.Id == ended.PluginInstanceId), Arg.Any<CancellationToken>());
        await enforcer.DidNotReceiveWithAnyArgs().EnforceModuleAsync(default!, default);
    }

    [Fact]
    public async Task An_application_that_could_not_be_evaluated_is_tried_again_and_does_not_stop_the_others()
    {
        var failing = await ApplicationEndedAsync();
        var sound = await ApplicationEndedAsync();
        upkeep.Set(UpkeepStates.Of(endedUpdates: [failing, sound]));
        applicationEnforcer.TryEnforceAsync(Arg.Any<WorkloadApplication>(), Arg.Any<CancellationToken>()).Returns(true);
        applicationEnforcer.TryEnforceAsync(
                Arg.Is<WorkloadApplication>(application => application.Id == failing.PluginInstanceId), Arg.Any<CancellationToken>())
            .Returns(false, true);

        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await applicationEnforcer.Received(2).TryEnforceAsync(
            Arg.Is<WorkloadApplication>(application => application.Id == failing.PluginInstanceId), Arg.Any<CancellationToken>());
        await applicationEnforcer.Received(1).TryEnforceAsync(
            Arg.Is<WorkloadApplication>(application => application.Id == sound.PluginInstanceId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_ended_update_of_neither_a_plugin_nor_an_application_is_settled_without_an_evaluation()
    {
        upkeep.Set(UpkeepStates.Of(endedUpdates: [new PluginUpdateEnded(Guid.NewGuid(), Now.AddMinutes(-1))]));

        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await applicationEnforcer.DidNotReceiveWithAnyArgs().TryEnforceAsync(default!, default);
        await enforcer.DidNotReceiveWithAnyArgs().EnforceModuleAsync(default!, default);
    }

    private async Task<PluginUpdateEnded> ApplicationEndedAsync()
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var application = new WorkloadApplication(
            Guid.NewGuid(), "matter-bridge", "Matter bridge",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>()), null, Now.AddDays(-1));
        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return new PluginUpdateEnded(application.Id, Now.AddMinutes(-1));
    }

    private async Task<PluginUpdateEnded> EndedAsync(string pluginTypeId, int minutesAgo)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = new PluginInstance(Guid.NewGuid(), pluginTypeId, pluginTypeId, isEnabled: true, Now.AddDays(-1));
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return new PluginUpdateEnded(instance.Id, Now.AddMinutes(-minutesAgo));
    }
}
