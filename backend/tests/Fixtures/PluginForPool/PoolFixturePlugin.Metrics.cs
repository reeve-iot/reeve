using System.Diagnostics.Metrics;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin
{
    private Meter? _meter;
    private Counter<long>? _commands;

    private void StartMeter()
    {
        if (Setting("meter", "") != "on")
        {
            return;
        }

        _meter = new Meter(new MeterOptions("Reeve.Plugins.PoolFixture")
        {
            Tags = [new KeyValuePair<string, object?>("instance_id", Setting("meter-instance", ""))],
        });
        _commands = _meter.CreateCounter<long>("reeve_pool_fixture_commands_total");
    }

    private void CountCommand(string commandName) =>
        _commands?.Add(1, new KeyValuePair<string, object?>("command", commandName));

    private void StopMeter() => _meter?.Dispose();
}
