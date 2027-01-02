using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveValueReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task The_capability_value_reader_answers_the_held_value_without_a_database_command()
    {
        var device = await SeedAsync();
        await using var services = Services();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await CanonicalCapabilityValueReader.TryReadAsync(scopes, device.DeviceId, "light.brightness", CancellationToken.None);
        await world.ReportAsync(device, TestLamps.Light(brightness: 80));
        var before = world.Commands.Count;

        var value = await CanonicalCapabilityValueReader.TryReadAsync(
            scopes, device.DeviceId, "light.brightness", CancellationToken.None);

        world.Commands.Count.Should().Be(before);
        value.Should().Be(new CanonicalCapabilityValue("80"));
    }

    [Fact]
    public async Task The_state_change_condition_judges_the_held_value_without_a_database_command()
    {
        var device = await SeedAsync();
        await using var services = Services();
        var condition = new StateChangeStateCondition(services.GetRequiredService<IServiceScopeFactory>());
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = device.DeviceId.ToString(),
            ["canonicalCapabilityKey"] = "light.brightness",
            ["operator"] = "gt",
            ["toValue"] = "50",
        };
        await condition.IsSatisfiedAsync(config, CancellationToken.None);
        await world.ReportAsync(device, TestLamps.Light(brightness: 90));
        var before = world.Commands.Count;

        var satisfied = await condition.IsSatisfiedAsync(config, CancellationToken.None);

        world.Commands.Count.Should().Be(before);
        satisfied.Should().BeTrue();
    }

    [Fact]
    public async Task The_helper_context_reads_the_held_state_without_a_database_command()
    {
        var name = $"Lamp{Guid.NewGuid():N}";
        var device = await SeedAsync(name, """{"watts":1}""");
        await using var services = Services();
        var builder = Builder(services, device, name);
        var id = device.DeviceId.ToString("N");
        var brightness = $"${{device.{id}.light.brightness}}";
        var watts = $"jsonPath(${{deviceRaw.{id}}}, \"$.watts\", \"Number\")";
        await EvaluateAsync(builder, id, brightness);
        await world.ReportAsync(device, TestLamps.Light(brightness: 65), """{"watts":42}""");
        var before = world.Commands.Count;

        var typed = await EvaluateAsync(builder, id, brightness);
        var raw = await EvaluateAsync(builder, id, watts);

        world.Commands.Count.Should().Be(before);
        Convert.ToDouble(typed).Should().Be(65);
        Convert.ToDouble(raw).Should().Be(42);
    }

    [Fact]
    public async Task The_helper_context_tells_a_device_with_a_late_report_from_one_with_a_fresh_report()
    {
        var name = $"Lamp{Guid.NewGuid():N}";
        var device = await SeedAsync(name);
        await using var services = Services();
        var builder = Builder(services, device, name);

        await world.ReportAsync(device, TestLamps.Light(brightness: 65), reportedAtUtc: world.Clock.UtcNow.AddMinutes(-10));
        var late = await FreshDevicesAsync(builder, device.DeviceId.ToString("N"));
        await world.ReportAsync(device, TestLamps.Light(brightness: 70), reportedAtUtc: world.Clock.UtcNow);
        var fresh = await FreshDevicesAsync(builder, device.DeviceId.ToString("N"));

        late.Should().BeEmpty();
        fresh.Should().Equal(device.DeviceId);
    }

    private static async Task<IReadOnlySet<Guid>> FreshDevicesAsync(HelperEvaluationContextBuilder builder, string id) =>
        (await builder.BuildAsync(null, new HashSet<string> { id }, $"${{device.{id}.light.brightness}}", CancellationToken.None)).FreshDevices;

    private HelperEvaluationContextBuilder Builder(ServiceProvider services, SeededDevice device, string name)
    {
        var view = new FakeDeviceView();
        view.Set(DeviceState.Load(
        [
            new DeviceRow(device.DeviceId, name, "Light", null,
                [new SourceRow(device.SourceId, device.PluginInstanceId, device.ExternalId, 0, "Light")]),
        ]));
        return new HelperEvaluationContextBuilder(
            world.Clock, HomeConfigs.Default, view, services.GetRequiredService<DeviceIngestViewCache>(), world.States,
            Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()));
    }

    private static async Task<object?> EvaluateAsync(HelperEvaluationContextBuilder builder, string id, string body)
    {
        var scope = await builder.BuildAsync(null, new HashSet<string> { id }, body, CancellationToken.None);
        var typed = ExpressionTyper.Type(body, scope.Typing);
        typed.Tree.Should().NotBeNull();
        return TypedExpressionEvaluator.Evaluate(typed.Tree!, await scope.EvaluationAsync(typed.Tree!, CancellationToken.None));
    }

    private async Task<SeededDevice> SeedAsync(string? name = null, string? raw = null) =>
        await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), raw, name);

    private ServiceProvider Services() =>
        world.Services(world.States, services => services.AddSingleton(world.IngestViews));
}
