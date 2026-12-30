using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolWorkloadGateTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(1, 16)]
    [InlineData(3, 32)]
    public async Task A_device_report_is_sent_at_once_while_awaited_workload_commands_fill_their_places(int instances, int admitted)
    {
        var host = new ParkingHost();
        using var gate = new GatedPoolCaller(host, new FakeTimeProvider());
        var plugins = Enumerable.Range(0, instances).Select(_ => Plugin.Create(gate)).ToList();

        var commands = plugins.SelectMany(plugin => Enumerable.Range(0, 20).Select(_ => plugin.AwaitCommandAsync())).ToList();

        try
        {
            host.Awaited.Should().Be(admitted);
            var reports = plugins.Select(plugin => plugin.ReportAsync()).ToList();
            await Task.WhenAll(reports).WaitAsync(Guard);
            host.Reported.Should().Be(instances);
        }
        finally
        {
            host.Release();
        }

        await Task.WhenAll(commands).WaitAsync(Guard);
    }

    private sealed class Plugin
    {
        private readonly Guid id;
        private readonly HostCalls calls;
        private readonly PoolWorkloadCommandSender sender;

        private Plugin(Guid id, HostCalls calls)
        {
            this.id = id;
            this.calls = calls;
            sender = new PoolWorkloadCommandSender(id, calls);
        }

        public static Plugin Create(IPoolCaller caller)
        {
            var id = Guid.NewGuid();
            return new Plugin(id, new HostCalls(TestIdentity.Of(id), caller));
        }

        public Task<WorkloadCommandAwaitResult> AwaitCommandAsync() =>
            sender.SendAdapterCommandAndAwaitAsync("bridge", new AdapterCommand("set", Guid.NewGuid(), "{}"), TimeSpan.FromSeconds(20));

        public Task<PoolEmpty> ReportAsync() =>
            calls.OrderedAsync(
                BaselineTargets.DeviceEvent,
                new InstanceRef(id),
                PoolPluginJson.Default.InstanceRef,
                PoolProtocolJson.Default.PoolEmpty,
                CancellationToken.None);
    }

    private sealed class ParkingHost : IPoolCaller
    {
        private readonly ConcurrentQueue<Action> parked = new();
        private int awaited;
        private int reported;
        private volatile bool released;

        public int Awaited => Volatile.Read(ref awaited);

        public int Reported => Volatile.Read(ref reported);

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            if (target != WorkloadTargets.SendAwait)
            {
                Interlocked.Increment(ref reported);
                return Task.FromResult((TResponse)(object)new PoolEmpty());
            }

            Interlocked.Increment(ref awaited);
            var answer = new TaskCompletionSource<TResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Answer() => answer.TrySetResult((TResponse)(object)new WorkloadAwaitResponse(WorkloadCommandAwaitOutcome.Timeout, null));
            parked.Enqueue(Answer);
            if (released)
            {
                Answer();
            }

            return answer.Task;
        }

        public void Release()
        {
            released = true;
            while (parked.TryDequeue(out var answer))
            {
                answer();
            }
        }
    }
}
