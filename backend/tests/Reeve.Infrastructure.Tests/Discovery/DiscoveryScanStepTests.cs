using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Maintenance.Registration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryScanStepTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_scan_asks_the_network_and_the_running_plugins_and_counts_a_device_both_saw_once()
    {
        plugins.GetDiscoveryProviders().Returns([Finds("unifi", "lamp", "plug")]);

        var outcome = await Step(Finds("mdns", "lamp")).RunAsync(CancellationToken.None);

        outcome.Should().Be(new StepOutcome.Done("2 devices seen"));
        (await StoredAsync()).Should().BeEquivalentTo("lamp", "plug");
    }

    [Fact]
    public async Task A_provider_that_fails_costs_nothing_of_what_the_others_found()
    {
        plugins.GetDiscoveryProviders().Returns([Fails("unifi", "the controller is away")]);

        var outcome = await Step(Finds("mdns", "lamp")).RunAsync(CancellationToken.None);

        outcome.Should().Be(new StepOutcome.Done("1 device seen"));
        (await StoredAsync()).Should().BeEquivalentTo("lamp");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "discovery.provider.error"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_scan_in_which_every_provider_failed_fails_and_names_each_reason()
    {
        plugins.GetDiscoveryProviders().Returns([Fails("unifi", "the controller is away")]);

        var scan = () => Step(Fails("mdns", "no network")).RunAsync(CancellationToken.None);

        (await scan.Should().ThrowAsync<AggregateException>())
            .Which.Message.Should().Contain("mdns: no network").And.Contain("unifi: the controller is away");
    }

    [Fact]
    public async Task A_provider_that_never_answers_does_not_hold_a_stopped_scan()
    {
        using var stop = new CancellationTokenSource();
        var scan = Step(new StubProvider("mdns", () => new TaskCompletionSource<IReadOnlyList<DiscoveredCandidate>>().Task))
            .RunAsync(stop.Token);

        await stop.CancelAsync();

        await FluentActions.Awaiting(() => scan).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(42)]
    public void The_detail_of_a_scan_gives_its_count_back(int devices) =>
        DiscoveryScanSummary.Parse(new DiscoveryScanSummary(devices).ToString()).DevicesSeen.Should().Be(devices);

    [Fact]
    public void The_scan_runs_in_the_configured_interval()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Discovery:IntervalSeconds"] = "90" })
            .Build();

        new ServiceCollection().AddDiscoverySteps(configuration).BuildServiceProvider()
            .GetRequiredService<MaintenanceStepDefinition>()
            .Should().Be(new MaintenanceStepDefinition(
                "discovery-scan", TimeSpan.FromSeconds(90), TimeSpan.FromMinutes(2), typeof(DiscoveryScanStep)));
    }

    private DiscoveryScanStep Step(params IDiscoveryProvider[] network)
    {
        var writer = new DiscoveryCandidateWriter(
            db,
            TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend()).ForCore("discovery"),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            audit,
            Options.Create(new DiscoveryOptions()),
            TestDomainMetrics.Create(),
            Substitute.For<ISystemClock>(),
            NullLogger<DiscoveryCandidateWriter>.Instance);
        return new DiscoveryScanStep(
            network, plugins, writer, audit, TestDomainMetrics.Create(), NullLogger<DiscoveryScanStep>.Instance);
    }

    private Task<List<string>> StoredAsync() => db.DiscoveredCandidates.AsNoTracking().Select(row => row.Identifier).ToListAsync();

    private static StubProvider Finds(string type, params string[] identifiers) => new(type, () =>
        Task.FromResult<IReadOnlyList<DiscoveredCandidate>>(
            [.. identifiers.Select(identifier => new DiscoveredCandidate("test", identifier, null, new Dictionary<string, object?>()))]));

    private static StubProvider Fails(string type, string reason) => new(type, () => throw new InvalidOperationException(reason));

    private sealed class StubProvider(string type, Func<Task<IReadOnlyList<DiscoveredCandidate>>> discover) : IDiscoveryProvider
    {
        public string ProviderType => type;

        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) => discover();
    }
}
