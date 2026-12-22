using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Devices.Live;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Tests.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Devices.Live;

public sealed class DeviceConfigGroupTests : IAsyncLifetime
{
    private static readonly Guid DeviceA = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid DeviceB = Guid.Parse("00000000-0000-0000-0000-0000000000b2");

    private readonly FakeDeviceView view = new();
    private readonly DeviceAccessChangeSource changes = new();
    private readonly MatterBridgeStateSignal matter = new();
    private readonly Channel<string> signals = Channel.CreateUnbounded<string>();
    private readonly ServiceProvider services;
    private readonly ConfigReaction<DeviceState> reaction;

    public DeviceConfigGroupTests()
    {
        services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(changes)
            .AddSingleton(matter)
            .AddDeviceConfigGroup()
            .AddSingleton<IConfigView<DeviceState>>(view)
            .BuildServiceProvider();
        reaction = services.GetServices<IHostedService>().OfType<ConfigReaction<DeviceState>>().Single();
        changes.Subscribe(() => signals.Writer.TryWrite("access"));
        matter.Subscribe(() => signals.Writer.TryWrite("matter"));
    }

    public async ValueTask InitializeAsync()
    {
        Hold(Row(DeviceA));
        await reaction.StartAsync(CancellationToken.None);
        (await signals.NextAsync()).Should().Be("access", "the first state introduces every device");
        (await signals.NextAsync()).Should().Be("matter");
    }

    public async ValueTask DisposeAsync()
    {
        await reaction.StopAsync(CancellationToken.None);
        await services.DisposeAsync();
    }

    [Fact]
    public async Task Another_set_of_devices_tells_the_access_subscribers_and_the_matter_bridge()
    {
        Hold(Row(DeviceB));

        (await signals.NextAsync()).Should().Be("access");
        (await signals.NextAsync()).Should().Be("matter");
    }

    [Fact]
    public async Task A_rename_tells_the_matter_bridge_alone()
    {
        Hold(Row(DeviceA) with { FriendlyName = "Renamed" });

        (await signals.NextAsync()).Should().Be("matter");
    }

    [Fact]
    public async Task A_failing_access_subscriber_cannot_skip_the_matter_bridge()
    {
        using var failing = changes.Subscribe(() => throw new InvalidOperationException("subscriber"));

        Hold(Row(DeviceA), Row(DeviceB));

        (await signals.NextAsync()).Should().Be("access");
        (await signals.NextAsync()).Should().Be("matter");
    }

    private void Hold(params DeviceRow[] rows) => view.Set(DeviceState.Load(rows, view.TryGet()));

    private static DeviceRow Row(Guid id) => new(id, "Device", "Light", null, []);
}
