using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class DeviceIngestViewInvalidationTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 3, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Reasserting_source_health_drops_the_cached_view()
    {
        await using var rig = await ArrangeAsync();
        await rig.WarmAsync();

        using var scope = rig.Provider.CreateScope();
        var runtime = new PluginDeviceRuntimeService(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            rig.Clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            new NoOpDeviceRealtimeNotifier(),
            NullLogger<PluginDeviceRuntimeService>.Instance,
            rig.Cache);
        var written = await runtime.ReassertSourceHealthAsync(
            rig.DeviceId, rig.SourceId, ContractSourceHealth.Offline, Start.AddSeconds(1));

        written.Should().BePositive();
        await rig.ReadTwiceAsync();
        rig.Reads.Of(rig.DeviceId).Should().Be(2, "the health write moved the view, so exactly one read follows it");
    }

    [Fact]
    public async Task A_tracked_change_saved_inside_a_transaction_drops_the_view_only_when_it_commits()
    {
        await using var rig = await ArrangeAsync();
        await rig.WarmAsync();

        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == rig.DeviceId);
            device.SetFreshnessTtlSecondsOverride(120, Start.AddMinutes(1));
            await context.SaveChangesAsync();
            await rig.ReadTwiceAsync();
            rig.Reads.Of(rig.DeviceId).Should().Be(1, "the save is not committed yet");

            await transaction.CommitAsync();
        }

        await rig.ReadTwiceAsync();
        rig.Reads.Of(rig.DeviceId).Should().Be(2);
    }

    [Fact]
    public async Task A_tracked_change_in_a_rolled_back_transaction_still_drops_the_view()
    {
        await using var rig = await ArrangeAsync();
        await rig.WarmAsync();

        using var scope = rig.Provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var device = await context.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == rig.DeviceId);
            device.SetFreshnessTtlSecondsOverride(120, Start.AddMinutes(1));
            await context.SaveChangesAsync();

            await transaction.RollbackAsync();
        }

        await rig.ReadTwiceAsync();
        rig.Reads.Of(rig.DeviceId).Should().Be(2);
    }

    private static LogicalDeviceService CreateService(Rig rig, ReeveDbContext context)
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.UserId.Returns(Guid.NewGuid());
        currentUser.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(x => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)x[1], true, true, "RolePermissions", null)));
        return new LogicalDeviceService(
            context,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            rig.Clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            currentUser,
            authorization,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), global::NSubstitute.Substitute.For<global::Reeve.Cluster.IChangeLog>());
    }

    private static async Task<Rig> ArrangeAsync()
    {
        var clock = new TestClock(Start);
        var seed = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        seed.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            seed, deviceId, "src-1", "Switch", "Switch", null, DeviceAvailability.Online, Start, instanceId);
        seed.SaveChanges();
        var sourceId = seed.LogicalDevices.AsNoTracking().Include(d => d.Sources).Single(d => d.Id == deviceId).Sources.Single().Id;

        var connectionString = seed.Database.GetConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddSingleton<ISystemClock>(clock);
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
        return new Rig(seed, services.BuildServiceProvider(), clock, deviceId, sourceId);
    }

    private sealed class Rig(ReeveDbContext seed, ServiceProvider provider, TestClock clock, Guid deviceId, Guid sourceId)
        : IAsyncDisposable
    {
        public ServiceProvider Provider => provider;

        public TestClock Clock => clock;

        public Guid DeviceId => deviceId;

        public Guid SourceId => sourceId;

        public DeviceIngestViewCache Cache => provider.GetRequiredService<DeviceIngestViewCache>();

        public IngestViewReads Reads => provider.GetRequiredService<IngestViewReads>();

        public async Task WarmAsync() => (await Cache.GetAsync(deviceId, default)).Should().NotBeNull();

        public async Task ReadTwiceAsync()
        {
            await Cache.GetAsync(deviceId, default);
            await Cache.GetAsync(deviceId, default);
        }

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await seed.DisposeAsync();
        }
    }
}
