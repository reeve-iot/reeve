using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BabyMonitor.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorListeningAcrossReplicasTests : IAsyncLifetime, IBabyMonitorMessageSender
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly Guid member = Guid.NewGuid();
    private readonly Guid camera = Guid.NewGuid();
    private Guid profileId;
    private BackendTestCluster cluster = null!;
    private ClusterSilo listening = null!;
    private ClusterSilo other = null!;

    public enum Withdrawal { Right, Membership, Retirement, Deletion }

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(0);
        var setup = new SiloSetup { Services = Configure };
        listening = await cluster.AddSiloAsync(setup);
        other = await cluster.AddSiloAsync(setup);
        await SaveAsync(listening, db =>
        {
            var now = DateTimeOffset.UtcNow;
            db.SeedHome(SeedIds.HomeId);
            LogicalDeviceTestBuilder.AddLogicalDevice(db, camera, "cam", "Nursery camera", "Camera", null, DeviceAvailability.Online, now);
            db.Users.Add(new User(member, "alex", "Alex", null, UserStatus.Active, false));
            db.UserRoles.Add(new UserRole(member, SeedIds.PowerUserRoleId, now));
            var profile = new BabyMonitorProfile(Guid.NewGuid(), member, now);
            profile.Configure(new BabyMonitorProfileSettings("Nursery", camera, ["crying"], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null), now);
            profile.SetMembers([member]);
            profileId = profile.Id;
            db.BabyMonitorProfiles.Add(profile);
            return Task.CompletedTask;
        });
        await Spin.UntilAsync(
            () => cluster.Silos.All(silo => silo.Main.GetRequiredService<IConfigView<BabyMonitorHousehold>>().Current.Find(profileId) is not null),
            Generous,
            "a replica did not learn of the profile");
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Theory]
    [InlineData(Withdrawal.Right)]
    [InlineData(Withdrawal.Membership)]
    [InlineData(Withdrawal.Retirement)]
    [InlineData(Withdrawal.Deletion)]
    public async Task A_withdrawal_saved_on_this_replica_ends_listening_at_the_next_report(Withdrawal withdrawal)
    {
        await using var scope = listening.Main.CreateAsyncScope();
        var service = Service(scope);
        var session = await StartListeningAsync(service);

        await WithdrawAsync(listening, withdrawal);

        await service.Invoking(it => it.HeartbeatAsync(member, profileId, session)).Should().ThrowAsync<BabyMonitorAccessRevokedException>();
        await service.Invoking(it => it.HeartbeatAsync(member, profileId, session)).Should().ThrowAsync<BabyMonitorSessionUnknownException>();
    }

    [Theory]
    [InlineData(Withdrawal.Right)]
    [InlineData(Withdrawal.Membership)]
    [InlineData(Withdrawal.Retirement)]
    [InlineData(Withdrawal.Deletion)]
    public async Task A_withdrawal_saved_by_another_replica_ends_listening(Withdrawal withdrawal)
    {
        await using var scope = listening.Main.CreateAsyncScope();
        var service = Service(scope);
        var session = await StartListeningAsync(service);

        await WithdrawAsync(other, withdrawal);

        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    await service.HeartbeatAsync(member, profileId, session);
                    return false;
                }
                catch (BabyMonitorAccessRevokedException)
                {
                    return true;
                }
            },
            Generous,
            "the listening replica went on renewing the session");
        await service.Invoking(it => it.HeartbeatAsync(member, profileId, session)).Should().ThrowAsync<BabyMonitorSessionUnknownException>();
    }

    Task IBabyMonitorMessageSender.SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task<Guid> StartListeningAsync(BabyMonitorSessionService service)
    {
        var session = (await service.StartAsync(member, profileId, new BabyMonitorStartSessionRequest("phone"))).SessionId;
        await service.HeartbeatAsync(member, profileId, session);
        return session;
    }

    private Task WithdrawAsync(ClusterSilo silo, Withdrawal withdrawal) => SaveAsync(silo, async db =>
    {
        var now = DateTimeOffset.UtcNow;
        switch (withdrawal)
        {
            case Withdrawal.Right:
                db.DeviceAccessOverrides.Add(new DeviceAccessOverride(member, camera, DeviceAccessOverrideMode.Hidden, now));
                break;
            case Withdrawal.Membership:
                (await db.BabyMonitorProfiles.Include(profile => profile.Members).SingleAsync(profile => profile.Id == profileId)).SetMembers([]);
                break;
            case Withdrawal.Retirement:
                var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == camera);
                db.LogicalDevices.Add(LogicalDevice.RehomeSource(device, device.Sources.Single().Id, "Sensor", null, Guid.NewGuid(), now.AddSeconds(1)).Target);
                break;
            case Withdrawal.Deletion:
                db.LogicalDevices.Remove(await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == camera));
                break;
        }
    });

    private BabyMonitorSessionService Service(AsyncServiceScope scope)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var accessContexts = new DeviceAccessContextProvider(
            listening.Main.GetRequiredService<IConfigView<AccessState>>(), authorization, accessor,
            new StubHomeConfig(() => listening.Main.GetRequiredService<IConfigView<HomeConfig>>().TryGet()),
            NullLogger<DeviceAccessContextProvider>.Instance);
        var useAccess = new BabyMonitorUseAccess(listening.Main.GetRequiredService<IConfigView<BabyMonitorHousehold>>(), accessContexts, clock);
        return new BabyMonitorSessionService(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), authorization, accessContexts, clock, useAccess,
            listening.Main.GetRequiredService<IBackendCluster>(), Options.Create(new BabyMonitorOptions { Enabled = true }),
            NullLogger<BabyMonitorSessionService>.Instance);
    }

    private static async Task SaveAsync(ClusterSilo silo, Func<ReeveDbContext, Task> change)
    {
        await using var scope = silo.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    private string Database() =>
        new NpgsqlConnectionStringBuilder(cluster.StoreConnectionString) { SearchPath = null, Pooling = false }.ConnectionString;

    private void Configure(IServiceCollection services)
    {
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PrimaryDatabase"] = Database() })
            .Build());
        services.AddDbContext<ReeveDbContext>(
            (provider, options) => options.UseNpgsql(Database()).UseTimescaleDb().AddInterceptors(provider.GetServices<IInterceptor>()),
            optionsLifetime: ServiceLifetime.Singleton);
        services.AddClusterBus();
        services.AddSingleton(Substitute.For<IAlertRegistry>());
        services.AddSingleton<IReplicaIdentity>(new ReplicaIdentity("replica"));
        services.AddSingleton<DeviceAccessChangeSource>();
        services.Configure<BabyMonitorOptions>(options => options.Enabled = true);
        services.AddConfigurationCore().AddConfigurationWatch().AddHomeConfigGroup().AddAccessConfigGroup().AddBabyMonitorConfigGroup();
        services.AddSingleton(provider =>
        {
            var cameras = Substitute.For<IBabyMonitorCameraReader>();
            cameras.ReadAsync(camera, Arg.Any<CancellationToken>()).Returns(new BabyMonitorCameraReading(true, false, null));
            return new BabyMonitorRooms(
                provider.GetRequiredService<IConfigView<BabyMonitorHousehold>>(), cameras, Substitute.For<ICameraMotionReader>(),
                Substitute.For<IBabyMonitorPictureProbe>(), this, provider.GetRequiredService<IOptions<BabyMonitorOptions>>(),
                TimeProvider.System, TimeProvider.System.GetUtcNow(), NullLogger<BabyMonitorRoom>.Instance);
        });
        services.AddBackendSiloService<BabyMonitorRooms>();
    }
}
