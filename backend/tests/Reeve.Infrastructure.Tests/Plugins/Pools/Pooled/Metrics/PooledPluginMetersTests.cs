using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Metrics;

public sealed class PooledPluginMetersTests : IDisposable
{
    private readonly PooledPluginMeters meters = new(NullLogger<PooledPluginMeters>.Instance);
    private readonly PoolHandlerRegistry registry = new();
    private readonly string prefix = "Reeve.Plugins.Mirror" + Guid.NewGuid().ToString("N");
    private readonly List<string> alive = [];
    private readonly List<string> completed = [];
    private readonly MeterListener listener = new();
    private readonly Lock gate = new();

    public PooledPluginMetersTests()
    {
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name.StartsWith(prefix, StringComparison.Ordinal))
            {
                lock (gate)
                {
                    alive.Add(instrument.Meter.Name);
                }

                source.EnableMeasurementEvents(instrument);
            }
        };
        listener.MeasurementsCompleted = (instrument, _) =>
        {
            lock (gate)
            {
                completed.Add(instrument.Meter.Name);
            }
        };
        listener.Start();
        meters.Register(registry, PoolHostObservers.IdOf("backend", "pool"));
    }

    public void Dispose()
    {
        listener.Dispose();
        meters.Dispose();
    }

    [Fact]
    public async Task A_report_of_a_new_pool_process_replaces_the_mirror_of_the_former_one()
    {
        var former = Guid.NewGuid();
        var latter = Guid.NewGuid();

        await SendAsync(Report(former, "A", 1, 1));
        await SendAsync(Report(latter, "B", 1, 1));

        Names(alive).Should().BeEquivalentTo(prefix + "A", prefix + "B");
        Names(completed).Should().Contain(prefix + "A").And.NotContain(prefix + "B");
    }

    [Fact]
    public async Task A_report_of_the_same_pool_process_that_contradicts_a_declaration_is_refused()
    {
        var process = Guid.NewGuid();
        await SendAsync(Report(process, "A", 1, 1));

        var refused = async () => await SendAsync(Report(process, "B", 1, 1));

        (await refused.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        Names(completed).Should().NotContain(prefix + "A");
    }

    [Fact]
    public async Task The_mirror_is_released_when_the_pool_handlers_end()
    {
        using var ended = new CancellationTokenSource();
        var second = new PoolHandlerRegistry(ended.Token);
        meters.Register(second, PoolHostObservers.IdOf("backend", "other"));
        await SendAsync(Report(Guid.NewGuid(), "C", 1, 1), second);

        meters.Dispose();

        Names(completed).Should().Contain(prefix + "C");
    }

    private List<string> Names(List<string> source)
    {
        lock (gate)
        {
            return [.. source];
        }
    }

    private MetricsReport Report(Guid process, string name, int meterId, int instrumentId) => new(
        [new MetricMeter(meterId, prefix + name, null, [])],
        [new MetricInstrument(instrumentId, meterId, "c", MetricInstrumentKind.Counter, true, null, null, [], null)],
        [new MetricPoint(instrumentId, [], 1)],
        [],
        [],
        0,
        process);

    private Task SendAsync(MetricsReport report, PoolHandlerRegistry? from = null) =>
        (from ?? registry).TryFind(MetricsTargets.Report, out var handler)
            ? handler(new PoolRequestContext(MetricsTargets.Report, new Dictionary<string, string>()), JsonSerializer.SerializeToElement(report, PoolPluginJson.Default.MetricsReport), CancellationToken.None)
            : throw new InvalidOperationException("The metrics handler is not registered.");
}
