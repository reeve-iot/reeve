using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveUnansweredGrainTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task A_deciding_block_throws_instead_of_answering_the_stored_row()
    {
        var device = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        await using var services = world.Services(Unanswering(), more =>
            more.AddScoped<IAuthorizationService>(sp => world.Authorization(sp.GetRequiredService<ReeveDbContext>())));
        await using var scope = services.CreateAsyncScope();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = userId,
            Logger = Substitute.For<ILogger>(),
            Services = scope.ServiceProvider,
            Types = new Dictionary<string, ClosedPortType>(),
        };

        var act = () => new GetPropertyBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Target"] = new PropertyRef(device.DeviceId, "light.brightness") },
            context, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(NoAnswer);
    }

    [Fact]
    public async Task The_capability_value_reader_throws_instead_of_answering_the_stored_row()
    {
        var device = await SeedAsync();
        await using var services = world.Services(Unanswering(), more => more.AddSingleton(world.IngestViews));

        var act = () => CanonicalCapabilityValueReader.TryReadAsync(
            services.GetRequiredService<IServiceScopeFactory>(), device.DeviceId, "light.brightness", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(NoAnswer);
    }

    [Fact]
    public async Task An_accepted_command_stays_accepted()
    {
        var device = await SeedAsync();
        var userId = await world.SeedMemberAsync();
        await using var database = world.Database();
        var (plugins, _, sent) = LiveDeviceWorld.Plugin(device);

        var response = await world.DeviceService(database, plugins, Unanswering()).SendCanonicalCommandAsync(
            userId, device.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]));

        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
        sent.Should().ContainSingle();
        await world.CommandLog.FlushAsync(CancellationToken.None);
        (await database.DeviceCommandLogs.AsNoTracking().SingleAsync(log => log.LogicalDeviceId == device.DeviceId))
            .Status.Should().Be(CommandExecutionStatus.Accepted);
    }

    [Fact]
    public async Task The_joined_read_fails_like_the_single_read_while_one_grain_is_silent_and_answers_once_it_does()
    {
        var silentDevice = await SeedAsync();
        var others = new[] { await SeedAsync(), await SeedAsync() };
        await world.ReportAsync(silentDevice, TestLamps.Light(brightness: 70));
        var userId = await world.SeedMemberAsync();
        await using var database = world.Database();
        var silent = true;
        var service = world.DeviceService(
            database, LiveDeviceWorld.Plugin(silentDevice).Manager, SilentFor(silentDevice.DeviceId, () => silent));
        Guid[] asked = [others[0].DeviceId, silentDevice.DeviceId, others[1].DeviceId];

        var single = () => service.GetTypedDeviceAsync(userId, silentDevice.DeviceId);
        var joined = () => service.GetTypedDevicesBulkAsync(userId, asked);

        var ofSingle = (await single.Should().ThrowExactlyAsync<TimeoutException>()).Which;
        var ofJoined = (await joined.Should().ThrowExactlyAsync<TimeoutException>()).Which;
        ofJoined.Message.Should().Be(ofSingle.Message);
        silent = false;
        var answered = await joined();
        answered.Select(detail => detail.Id).Should().BeEquivalentTo(asked);
        answered.Single(detail => detail.Id == silentDevice.DeviceId)
            .CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    private const string NoAnswer = "no grain answers";

    private GrainDeviceStates Unanswering()
    {
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(_ => throw new InvalidOperationException(NoAnswer));
        return new GrainDeviceStates(cluster, world.Writer, world.Replicas, world.Lifetime);
    }

    private GrainDeviceStates SilentFor(Guid deviceId, Func<bool> silent)
    {
        var unanswered = Substitute.For<IDeviceGrain>();
        unanswered.ReadAsync(Arg.Any<Guid[]>())
            .Returns(_ => Task.FromException<DeviceReading>(new TimeoutException("the grain did not answer in time")));
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IDeviceGrain>(Arg.Any<Guid>(), Arg.Any<string?>())
            .Returns(call => silent() && call.Arg<Guid>() == deviceId ? unanswered : world.Grain(call.Arg<Guid>()));
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(grains);
        return new GrainDeviceStates(cluster, world.Writer, world.Replicas, world.Lifetime);
    }

    private Task<SeededDevice> SeedAsync() =>
        world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
}
