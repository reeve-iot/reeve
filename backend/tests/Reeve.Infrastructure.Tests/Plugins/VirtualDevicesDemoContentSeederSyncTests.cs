using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class VirtualDevicesDemoContentSeederSyncTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly string[] Catalogue = ["lamp", "plug", "sensor"];

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"demo-seeder-sync-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    private readonly IWorkloadSessionTerminator sessions = Substitute.For<IWorkloadSessionTerminator>();
    private readonly CountingTime time = new();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid workloadInstanceId;

    public VirtualDevicesDemoContentSeederSyncTests()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "virtual-devices", "Virtual Devices", true, Now));
        var workload = WorkloadInstance.Create(Guid.NewGuid(), instanceId, "virtual-devices", "simulator", Now);
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, Now);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, Now);
        workloadInstanceId = workload.Id;
        db.Workloads().WorkloadInstances.Add(workload);
        db.SaveAll();
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task Devices_arriving_one_by_one_are_all_waited_for()
    {
        Arrive("lamp");
        var waiting = Seeder().WaitForSyncedDevicesAsync(instanceId, Catalogue, CancellationToken.None);

        await AdvanceAsync(1);
        await AdvanceAsync(2);
        Arrive("plug");
        await AdvanceAsync(3);
        await AdvanceAsync(4);
        await CountingTime.UntilAsync(() => time.Timers == 5, "the seeder is still waiting for the third device");
        waiting.IsCompleted.Should().BeFalse();
        Arrive("sensor");
        time.Advance(Tick);

        (await waiting).Keys.Should().BeEquivalentTo(Catalogue);
        await sessions.Received(1).TerminateAsync(workloadInstanceId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Devices_already_there_are_answered_at_once_and_the_simulator_is_not_disturbed()
    {
        foreach (var sourceId in Catalogue)
        {
            Arrive(sourceId);
        }

        var devices = await Seeder().WaitForSyncedDevicesAsync(instanceId, Catalogue, CancellationToken.None);

        devices.Keys.Should().BeEquivalentTo(Catalogue);
        await sessions.DidNotReceiveWithAnyArgs().TerminateAsync(default, default!, default);
    }

    [Fact]
    public async Task Two_simulator_devices_merged_into_one_logical_device_both_count_as_arrived()
    {
        var device = Arrive("lamp");
        var second = new DeviceSource(instanceId, "plug", "light", null, Now);
        device.AttachSource(second, Now);
        db.DeviceSources.Add(second);
        db.SaveChanges();

        var devices = await Seeder().WaitForSyncedDevicesAsync(instanceId, ["lamp", "plug"], CancellationToken.None);

        devices.Should().Equal(new Dictionary<string, Guid> { ["lamp"] = device.Id, ["plug"] = device.Id });
    }

    [Fact]
    public async Task A_deadline_with_devices_missing_fails_the_run_by_name_and_builds_nothing()
    {
        Arrive("lamp");
        var seeding = SeedAsync(Seeder(Devices(HttpStatusCode.OK, """[{"sourceId":"lamp","room":"Kitchen"},{"sourceId":"plug"},{"sourceId":"sensor"}]""")));

        await CountingTime.UntilAsync(() => time.Timers == 1, "the seeder waits for the missing devices");
        time.Advance(VirtualDevicesDemoContentSeeder.SyncTimeout);
        var result = await seeding;

        result.Outcome.Should().Be(DemoSeedOutcome.DevicesMissing);
        result.DeviceCount.Should().Be(1);
        result.Detail.Should().Contain("1 of 3").And.Contain("plug, sensor").And.Contain("started again");
        (await db.Rooms.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "", "500")]
    [InlineData(HttpStatusCode.OK, "<html>", "could not be read")]
    [InlineData(HttpStatusCode.OK, "[]", "lists no devices")]
    public async Task A_catalogue_that_cannot_be_read_fails_the_run_before_any_wait(HttpStatusCode status, string body, string reason)
    {
        var result = await SeedAsync(Seeder(Devices(status, body)));

        result.Outcome.Should().Be(DemoSeedOutcome.SimulatorUnavailable);
        result.Detail.Should().Contain(reason);
        time.Timers.Should().Be(0);
    }

    [Fact]
    public void Only_the_first_missing_devices_are_named()
    {
        var detail = VirtualDevicesDemoContentSeeder.DescribeMissingDevices(1, 8, ["g", "f", "e", "d", "c", "b", "a"]);

        detail.Should().Contain("1 of 8").And.Contain("a, b, c, d, e and 2 more").And.NotContain("f,");
    }

    private async Task AdvanceAsync(int timers)
    {
        await CountingTime.UntilAsync(() => time.Timers == timers, "the seeder waits before it reads again");
        time.Advance(Tick);
    }

    private LogicalDevice Arrive(string sourceId)
    {
        var device = new LogicalDevice(
            Guid.NewGuid(), "light", sourceId, roomId: null, new DeviceSource(instanceId, sourceId, "light", null, Now), Now);
        db.LogicalDevices.Add(device);
        db.SaveChanges();
        return device;
    }

    private static Task<DemoSeedResult> SeedAsync(VirtualDevicesDemoContentSeeder seeder) =>
        seeder.SeedAsync(new DemoContentTarget(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), false), CancellationToken.None);

    private VirtualDevicesDemoContentSeeder Seeder(IHttpClientFactory? http = null)
    {
        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetInputPlugin(instanceId).Returns(Substitute.For<IInputPlugin>());
        return new VirtualDevicesDemoContentSeeder(
            db, db.Workloads(), http!, plugins, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            sessions, time, NullLogger<VirtualDevicesDemoContentSeeder>.Instance);
    }

    private static IHttpClientFactory Devices(HttpStatusCode status, string body)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new SimulatorHandler(status, body)));
        return factory;
    }

    private sealed class SimulatorHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.OK)
                : new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
