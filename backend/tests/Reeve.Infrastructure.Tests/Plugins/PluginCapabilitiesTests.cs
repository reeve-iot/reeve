using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginCapabilitiesTests
{
    [Fact]
    public void An_in_process_plugin_answers_the_interfaces_it_implements()
    {
        var plugin = new InProcessPlugin();

        PluginCapabilities.Of<IInputPlugin>(plugin).Should().BeSameAs(plugin);
        PluginCapabilities.Of<IOutputPlugin>(plugin).Should().BeNull();
        PluginCapabilities.Has<IInputPlugin>(plugin).Should().BeTrue();
        PluginCapabilities.Has<IOutputPlugin>(plugin).Should().BeFalse();
    }

    [Fact]
    public void A_capability_source_answers_through_its_lookup_even_when_the_object_also_implements_the_interface()
    {
        var other = new InProcessPlugin();
        var source = new SourcePlugin(other);

        PluginCapabilities.Of<IInputPlugin>(source).Should().BeSameAs(other);
        PluginCapabilities.Has<IInputPlugin>(source).Should().BeTrue();
    }

    [Fact]
    public void A_capability_source_that_answers_null_has_no_capability()
    {
        var source = new SourcePlugin(null);

        PluginCapabilities.Of<IInputPlugin>(source).Should().BeNull();
        PluginCapabilities.Has<IInputPlugin>(source).Should().BeFalse();
    }

    [Fact]
    public void A_null_plugin_has_no_capability()
    {
        PluginCapabilities.Of<IInputPlugin>((IReevePlugin?)null).Should().BeNull();
        PluginCapabilities.Of<IInputPlugin>((IPluginFactory?)null).Should().BeNull();
        PluginCapabilities.Has<IInputPlugin>(null).Should().BeFalse();
    }

    private class InProcessPlugin : IInputPlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SourcePlugin(InProcessPlugin? answer) : InProcessPlugin, IPluginCapabilitySource
    {
        public T? TryGetCapability<T>()
            where T : class => answer as T;
    }
}
