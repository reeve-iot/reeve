using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class BaselineHostEndpointsTests
{
    [Fact]
    public async Task A_raw_state_sent_late_reaches_the_sink_with_the_time_of_its_report()
    {
        var reportedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var sink = DispatchProxy.Create<ITimedSink, RecordingTimedSink>();

        await ReportAsync(sink, reportedAt);
        await ReportAsync(sink, null);

        ((RecordingTimedSink)(object)sink).States.Should().Equal(("on", reportedAt), ("on", null));
    }

    [Fact]
    public async Task A_report_the_database_does_not_take_ends_with_the_code_the_pool_repeats()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceStateChangedAsync(default!, default(string)!, default).ReturnsForAnyArgs(Task.FromException(new NpgsqlException("connection refused")));
        var refused = Substitute.For<IDeviceEventSink>();
        refused.DeviceStateChangedAsync(default!, default(string)!, default).ReturnsForAnyArgs(Task.FromException(new FormatException("bad state")));

        var unanswered = () => ReportAsync(sink, null);
        var failed = () => ReportAsync(refused, null);

        (await unanswered.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        (await failed.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().NotBe(PoolCallCodes.SessionEnded);
    }

    private static async Task ReportAsync(IDeviceEventSink sink, DateTimeOffset? observedAtUtc)
    {
        var replicaId = PoolReplicaId.New();
        var bindings = new PooledBindings([], NullLogger<PooledBindings>.Instance);
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), replicaId, host);
        bindings.Bind(binding);
        await using var pair = new LoopbackPair();
        new BaselineHostEndpoints(NamedBindings.Only(bindings)).Register(pair.A, replicaId);
        await pair.StartAsync();

        await pair.B.CallAsync(
            BaselineTargets.DeviceEvent,
            DeviceEventRequest.Create(binding.SubjectId, DeviceEventRequest.RawState, "device", stateJson: "on", observedAtUtc: observedAtUtc),
            PoolPluginJson.Default.DeviceEventRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            BindingMeta.Of(binding),
            CancellationToken.None);
    }

    internal interface ITimedSink : IDeviceEventSink, ISourceTimedDeviceStateSink;

    internal class RecordingTimedSink : DispatchProxy
    {
        public List<(string State, DateTimeOffset? ObservedAt)> States { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            States.Add(((string)args![1]!, args.OfType<DateTimeOffset>().Select(at => (DateTimeOffset?)at).SingleOrDefault()));
            return Task.CompletedTask;
        }
    }
}
