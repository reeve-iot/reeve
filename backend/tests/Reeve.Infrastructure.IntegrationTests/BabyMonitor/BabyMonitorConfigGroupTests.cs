using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BabyMonitor.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorConfigGroupTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid alex = Guid.NewGuid();
    private readonly Guid sam = Guid.NewGuid();
    private string connectionString = null!;
    private Guid camera;
    private Guid profileId;
    private ServiceProvider services = null!;

    private BabyMonitorProfileSnapshot? Profile => services.GetRequiredService<IConfigView<BabyMonitorHousehold>>().Current.Find(profileId);

    public async ValueTask InitializeAsync()
    {
        var name = $"baby_monitor_{Guid.NewGuid():N}";
        await using (var db = await TestDbContextFactory.CreateAsync(name))
        {
            db.SeedHome(SeedIds.HomeId);
            db.Users.AddRange(
                new User(alex, "alex", "Alex", null, UserStatus.Active, false), new User(sam, "sam", "Sam", null, UserStatus.Active, false));
            await db.SaveChangesAsync();
            camera = LogicalDeviceTestBuilder
                .AddLogicalDevice(db, Guid.NewGuid(), "cam", "Nursery camera", "Camera", null, DeviceAvailability.Online, Now).Id;
            var profile = new BabyMonitorProfile(Guid.NewGuid(), alex, Now);
            profile.Configure(Settings("crying"), Now);
            profile.SetMembers([alex, sam]);
            profileId = profile.Id;
            db.BabyMonitorProfiles.Add(profile);
            await db.SaveChangesAsync();
        }

        connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        services = Services(enabled: true);
        await ReloadAsync(services);
    }

    public async ValueTask DisposeAsync() => await services.DisposeAsync();

    [Fact]
    public async Task A_saved_profile_is_in_memory_when_the_save_returns()
    {
        Profile!.Members.Should().Equal(new Dictionary<Guid, string> { [alex] = "Alex", [sam] = "Sam" });

        await SaveAsync(async db => (await ProfileOf(db)).Configure(Settings("speech"), Now));
        Profile!.Rules.SoundClasses.Should().Equal("speech");

        await SaveAsync(async db => (await ProfileOf(db)).SetMembers([sam]));
        Profile!.Members.Keys.Should().Equal(sam);

        await SaveAsync(async db => db.BabyMonitorProfiles.Remove(await ProfileOf(db)));
        Profile.Should().BeNull();
    }

    [Fact]
    public async Task A_member_is_known_by_the_present_name_and_only_while_active()
    {
        await SaveAsync(async db => db.Entry(await db.Users.SingleAsync(user => user.Id == sam)).Property(user => user.DisplayName).CurrentValue = "Samantha");
        Profile!.Members[sam].Should().Be("Samantha");

        await SaveAsync(async db => db.Entry(await db.Users.SingleAsync(user => user.Id == sam)).Property(user => user.Status).CurrentValue = UserStatus.Disabled);
        Profile!.Members.Keys.Should().Equal(alex);
    }

    [Fact]
    public async Task A_retired_camera_is_no_camera_until_it_returns()
    {
        var sourceId = Guid.Empty;
        var replacement = Guid.Empty;
        await SaveAsync(async db =>
        {
            var device = await DeviceOf(db, camera);
            sourceId = device.Sources.Single().Id;
            var away = LogicalDevice.RehomeSource(device, sourceId, "Sensor", null, Guid.NewGuid(), Now.AddSeconds(1));
            replacement = away.Target.Id;
            db.LogicalDevices.Add(away.Target);
        });
        Profile!.CameraDeviceId.Should().BeNull();
        Profile!.Rules.CameraDeviceId.Should().BeNull();

        await SaveAsync(async db => LogicalDevice.RehomeSource(
            await DeviceOf(db, replacement), sourceId, "Camera", await DeviceOf(db, camera), Guid.NewGuid(), Now.AddSeconds(2)));
        Profile!.CameraDeviceId.Should().Be(camera);
        Profile!.Rules.CameraDeviceId.Should().Be(camera);
    }

    [Fact]
    public async Task A_deleted_camera_leaves_the_profile_without_one()
    {
        await SaveAsync(async db => db.LogicalDevices.Remove(await DeviceOf(db, camera)));

        Profile!.CameraDeviceId.Should().BeNull();
    }

    [Fact]
    public async Task With_the_deployment_option_off_no_profile_is_known()
    {
        await using var off = Services(enabled: false);
        await ReloadAsync(off);

        var household = off.GetRequiredService<IConfigView<BabyMonitorHousehold>>().Current;
        household.Find(profileId).Should().BeNull();
        household.ProfilesListeningTo(camera).Should().BeEmpty();
    }

    private static Task ReloadAsync(IServiceProvider provider) =>
        Task.WhenAll(provider.GetServices<IConfigSnapshot>().Select(snapshot => snapshot.ReloadAsync(CancellationToken.None)));

    private static Task<LogicalDevice> DeviceOf(ReeveDbContext db, Guid id) =>
        db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == id);

    private Task<BabyMonitorProfile> ProfileOf(ReeveDbContext db) =>
        db.BabyMonitorProfiles.Include(profile => profile.Members).SingleAsync(profile => profile.Id == profileId);

    private BabyMonitorProfileSettings Settings(string soundClass) =>
        new("Nursery", camera, [soundClass], BabyMonitorSoundSensitivity.Medium, null, false, 30, 5, null);

    private async Task SaveAsync(Func<ReeveDbContext, Task> change)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    private ServiceProvider Services(bool enabled) =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(Substitute.For<IClusterBus>())
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PrimaryDatabase"] = connectionString })
                .Build())
            .Configure<BabyMonitorOptions>(options => options.Enabled = enabled)
            .AddSingleton<ConfigurationDatabase>()
            .AddSingleton<IConfigChanges, ConfigChanges>()
            .AddDbContext<ReeveDbContext>((provider, options) => options.UseNpgsql(connectionString).UseTimescaleDb()
                .AddInterceptors(provider.GetServices<IInterceptor>()))
            .AddConfigurationWatch()
            .AddBabyMonitorConfigGroup()
            .BuildServiceProvider();
}
