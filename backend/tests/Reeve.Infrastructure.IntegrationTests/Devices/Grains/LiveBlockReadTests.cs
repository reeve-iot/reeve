using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.PluginAbstractions.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveBlockReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task GetProperty_reads_the_value_only_the_grain_holds()
    {
        var device = await SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Light(brightness: 70));
        await using var run = await RunAsync(device);

        var outputs = await new GetPropertyBlock().ExecuteAsync(
            Target(device, "light.brightness"), run.Context, CancellationToken.None);

        outputs["Value"].Should().Be(70d);
    }

    [Fact]
    public async Task WaitForProperty_is_done_on_a_value_only_the_grain_holds()
    {
        var device = await SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Light(brightness: 70));
        var expressions = Substitute.For<IWorkflowBlockExpressions>();
        expressions.Evaluate("Predicate", Arg.Any<IReadOnlyDictionary<string, object?>>())
            .Returns(call => call.ArgAt<IReadOnlyDictionary<string, object?>>(1)["value"] is double value && value > 50);
        await using var run = await RunAsync(device, expressions: expressions);

        var answer = await new WaitForPropertyBlock(TimeProvider.System).ExecuteOrWaitAsync(
            Target(device, "light.brightness"), run.Context, CancellationToken.None);

        answer.Should().BeOfType<WorkflowLeafAnswer.DoneAnswer>();
    }

    [Fact]
    public async Task GetRawDeviceProperty_reads_the_value_only_the_grain_holds()
    {
        var device = await SeedAsync(TestLamps.Light(vendorMode: "eco"), TestLamps.Light(vendorMode: "boost"));
        await using var run = await RunAsync(device);

        var outputs = await new GetRawDevicePropertyBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Device"] = new DeviceRef(device.DeviceId), ["PropertyKey"] = "vendor_mode" },
            run.Context, CancellationToken.None);

        outputs["Value"].Should().Be("boost");
    }

    [Fact]
    public async Task AdjustProperty_starts_from_the_value_only_the_grain_holds()
    {
        var device = await SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Light(brightness: 40));
        await using var run = await RunAsync(device);

        var next = await AdjustBrightnessAsync(run, device, 5);

        next.Should().Be(45d);
        run.Sent.Should().ContainSingle().Which.Values.Single().NumberValue.Should().Be(45);
    }

    [Fact]
    public async Task AdjustHue_starts_from_the_hue_only_the_grain_holds()
    {
        var device = await SeedAsync(Coloured(30), Coloured(200));
        await using var run = await RunAsync(device);

        var next = await TurnHueAsync(run, device, 10);

        next.Should().Be(210d);
        run.Sent.Should().ContainSingle().Which.Values.Single().ColorValue!.Hue.Should().Be(210);
    }

    [Fact]
    public async Task Two_brightness_adjustments_add_up_while_the_device_has_reported_neither()
    {
        var device = await SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Light(brightness: 40));
        await using var run = await RunAsync(device);

        await AdjustBrightnessAsync(run, device, 10);
        await AdjustBrightnessAsync(run, device, 10);

        run.Sent.Select(command => command.Values.Single().NumberValue).Should().Equal(50, 60);
    }

    [Fact]
    public async Task Two_hue_turns_add_up_while_the_device_has_reported_neither()
    {
        var device = await SeedAsync(Coloured(30), Coloured(200));
        await using var run = await RunAsync(device);

        await TurnHueAsync(run, device, 10);
        await TurnHueAsync(run, device, 10);

        run.Sent.Select(command => command.Values.Single().ColorValue!.Hue).Should().Equal(210, 220);
    }

    [Fact]
    public async Task Two_brightness_adjustments_add_up_when_the_state_is_read_from_the_database()
    {
        var device = await SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Light(brightness: 40));
        await using var run = await RunAsync(device, storedState: true);

        await AdjustBrightnessAsync(run, device, 10);
        await AdjustBrightnessAsync(run, device, 10);

        run.Sent.Select(command => command.Values.Single().NumberValue).Should().Equal(20, 30);
    }

    [Fact]
    public async Task Two_hue_turns_add_up_when_the_state_is_read_from_the_database()
    {
        var device = await SeedAsync(Coloured(30), Coloured(200));
        await using var run = await RunAsync(device, storedState: true);

        await TurnHueAsync(run, device, 10);
        await TurnHueAsync(run, device, 10);

        run.Sent.Select(command => command.Values.Single().ColorValue!.Hue).Should().Equal(40, 50);
    }

    private static Contracts.Devices.Canonical.LightDevice Coloured(double hue) =>
        TestLamps.Light(color: TestLamps.Hue(hue), colorMode: "hs");

    private static Dictionary<string, object?> Target(SeededDevice device, string key) =>
        new() { ["Target"] = new PropertyRef(device.DeviceId, key) };

    private static async Task<object?> AdjustBrightnessAsync(BlockRun run, SeededDevice device, double delta)
    {
        var inputs = Target(device, "light.brightness");
        inputs["Delta"] = delta;
        var outputs = await new AdjustPropertyBlock().ExecuteAsync(inputs, run.Context, CancellationToken.None);
        return outputs["Value"];
    }

    private static async Task<object?> TurnHueAsync(BlockRun run, SeededDevice device, double delta)
    {
        var inputs = new Dictionary<string, object?> { ["Light"] = new DeviceRef(device.DeviceId), ["Delta"] = delta };
        var outputs = await new AdjustHueBlock().ExecuteAsync(inputs, run.Context, CancellationToken.None);
        return outputs["Hue"];
    }

    private async Task<SeededDevice> SeedAsync(
        Contracts.Devices.Canonical.LightDevice stored, Contracts.Devices.Canonical.LightDevice held)
    {
        var device = await world.SeedAsync(stored, TestLamps.Descriptor());
        await world.ReportAsync(device, held);
        return device;
    }

    private async Task<BlockRun> RunAsync(
        SeededDevice device, bool storedState = false, IWorkflowBlockExpressions? expressions = null)
    {
        var userId = await world.SeedMemberAsync();
        var (plugins, _, sent) = LiveDeviceWorld.Plugin(device);
        var provider = world.Services(world.States, services =>
        {
            if (storedState)
            {
                services.AddSingleton(world.States);
                services.AddSingleton<ILiveDeviceStates>(sp =>
                    new StoredDeviceStates(sp.GetRequiredService<GrainDeviceStates>(), sp.GetRequiredService<IServiceScopeFactory>()));
            }

            services.AddScoped<IAuthorizationService>(sp => world.Authorization(sp.GetRequiredService<ReeveDbContext>()));
            services.AddScoped<IDeviceService>(sp => world.DeviceService(
                sp.GetRequiredService<ReeveDbContext>(), plugins, sp.GetRequiredService<ILiveDeviceStates>()));
        });
        var scope = provider.CreateAsyncScope();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = userId,
            Logger = Substitute.For<ILogger>(),
            Services = scope.ServiceProvider,
            Types = new Dictionary<string, ClosedPortType>(),
        };
        if (expressions is not null)
        {
            context = new WorkflowBlockContext
            {
                ExecutionId = context.ExecutionId,
                UserId = context.UserId,
                Logger = context.Logger,
                Services = context.Services,
                Types = context.Types,
                Expressions = expressions,
            };
        }

        return new BlockRun(provider, scope, context, sent);
    }

    private sealed record BlockRun(
        ServiceProvider Provider, AsyncServiceScope Scope, WorkflowBlockContext Context,
        List<DeviceCommand> Sent) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Scope.DisposeAsync();
            await Provider.DisposeAsync();
        }
    }
}
