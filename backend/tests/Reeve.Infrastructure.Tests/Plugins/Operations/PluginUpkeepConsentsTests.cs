using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Tests.Plugins.Operations;

public sealed class PluginUpkeepConsentsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 8, 5, 0, TimeSpan.Zero);

    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly IWorkloadConsentEnforcer enforcer = Substitute.For<IWorkloadConsentEnforcer>();
    private readonly ServiceProvider services;
    private readonly PluginUpkeepConsents consents;

    public PluginUpkeepConsentsTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase($"upkeep-consents-{Guid.NewGuid()}").Options;
        services = new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(options))
            .AddSingleton(updates)
            .AddSingleton(enforcer)
            .BuildServiceProvider();
        consents = new PluginUpkeepConsents(
            services.GetRequiredService<IServiceScopeFactory>(), new FakeTimeProvider(Now), NullLogger<PluginUpkeepConsents>.Instance);
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task Each_ended_update_is_enforced_once_even_one_that_lands_after_a_newer_one_was_seen()
    {
        var seen = await EndedAsync("acme.agent", minutesAgo: 1);
        var landedLater = await EndedAsync("acme.other", minutesAgo: 2);
        updates.EndedSinceAsync(Now.AddHours(-1), Arg.Any<CancellationToken>()).Returns([seen], [seen, landedLater]);

        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await enforcer.Received(1).EnforceModuleAsync("acme.agent", Arg.Any<CancellationToken>());
        await enforcer.Received(1).EnforceModuleAsync("acme.other", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_enforcement_is_tried_again_at_the_next_pass()
    {
        var ended = await EndedAsync("acme.agent", minutesAgo: 1);
        updates.EndedSinceAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns([ended]);
        enforcer.EnforceModuleAsync("acme.agent", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("database hiccup")), Task.CompletedTask);

        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);
        await consents.EnforceAfterEndedUpdatesAsync(TestContext.Current.CancellationToken);

        await enforcer.Received(2).EnforceModuleAsync("acme.agent", Arg.Any<CancellationToken>());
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
