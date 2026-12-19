using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class SystemAlertBusPooledSlotTests
{
    private const string Owner = "com.example.pooled";

    private readonly IPluginHostServicesFactory factory = Substitute.For<IPluginHostServicesFactory>();

    public SystemAlertBusPooledSlotTests()
    {
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices, IAsyncDisposable>()));
    }

    [Fact]
    public async Task An_entry_that_does_not_belong_to_a_type_in_a_pool_is_refused_and_its_subscriber_is_never_built()
    {
        var created = Substitute.For<IPooledAlertSubscribers>();
        var bus = Bus(created);
        var unpooled = new PluginAlertSubscriberType(typeof(Subscriber), Owner, PluginManifestPermissions.Empty);

        var replacement = await bus.ReplaceOwnedAsync(Owner, [unpooled], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Failed);
        replacement.Reason.Should().Contain("runs in a pool");
        bus.HoldsSlotsOf(Owner).Should().BeFalse();
        created.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task A_bus_without_the_pooled_subscribers_refuses_a_pooled_entry_and_names_why()
    {
        var bus = Bus(null);

        var replacement = await bus.ReplaceOwnedAsync(Owner, [InProcessAlertSubscribers.Entry(typeof(Subscriber), Owner)], RegistryCommits.Immediate, CancellationToken.None);

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Failed);
        replacement.Reason.Should().Contain("not available");
        bus.HoldsSlotsOf(Owner).Should().BeFalse();
    }

    [Fact]
    public async Task A_pooled_entry_is_matched_by_its_class_name_across_a_replace_so_one_slot_serves_each_alert_once()
    {
        var bus = Bus(null, withProvider: true);
        var seen = new List<string>();
        Subscriber.Seen = seen;
        var entry = InProcessAlertSubscribers.Entry(typeof(Subscriber), Owner);

        await bus.ReplaceOwnedAsync(Owner, [entry], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("before"));
        var replacement = await bus.ReplaceOwnedAsync(Owner, [entry with { Pooled = entry.Pooled! with { Version = "2.0.0" } }], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        seen.Should().Equal("before", "after");
    }

    private SystemAlertBus Bus(IPooledAlertSubscribers? pooled, bool withProvider = false)
    {
        var systemUsers = Substitute.For<IPluginSystemUserResolver>();
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddSingleton(factory);
        services.AddSingleton(systemUsers);
        var provider = services.BuildServiceProvider();
        return new SystemAlertBus([], NullLogger<SystemAlertBus>.Instance, provider, null, withProvider ? new InProcessAlertSubscribers(provider) : pooled);
    }

    private static RepairsIssueRaisedEvent Alert(string code) => new(
        IssueId: Guid.NewGuid(),
        PluginInstanceId: Guid.NewGuid(),
        Code: code,
        Severity: "Error",
        Message: "Something went wrong.",
        FixHint: null,
        RepairFlowId: null,
        RaisedAtUtc: DateTimeOffset.UnixEpoch);

    public sealed class Subscriber(IPluginHostServices host) : ISystemAlertSubscriber
    {
        public static List<string> Seen { get; set; } = [];

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            Seen.Add(alert.Code);
            return Task.CompletedTask;
        }
    }
}
