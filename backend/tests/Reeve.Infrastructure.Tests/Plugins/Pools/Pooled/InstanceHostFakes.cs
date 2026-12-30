using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class NamedBindings
{
    public static HostEndpoints Only(PooledBindings bindings, ILogger<HostEndpoints>? logger = null) =>
        new(bindings, new NoHosts(), static _ => null, logger ?? NullLogger<HostEndpoints>.Instance);

    private sealed class NoHosts : IPooledInstanceHosts
    {
        public ValueTask<PooledInstanceHost> GetAsync(Guid instanceId, string? askingPoolId, CancellationToken cancellationToken) =>
            ValueTask.FromException<PooledInstanceHost>(new PoolCallException(PluginCallCodes.InstanceUnknown, "No instance is served without a binding here."));
    }
}

internal sealed class ScriptedInstanceFacts : IPooledInstanceFacts
{
    public event Action? Changed;

    public InstanceRowFacts? Memory { get; set; }

    public InstanceRowFacts? Rows { get; set; }

    public Exception? Outage { get; set; }

    public int Reads { get; private set; }

    public void Publish(InstanceRowFacts? facts)
    {
        Memory = Rows = facts;
        Changed?.Invoke();
    }

    public void Announce() => Changed?.Invoke();

    public InstanceReading Current(Guid instanceId) => new(Memory, null);

    public Task<InstanceReading> LoadAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        Reads++;
        return Outage is { } outage ? Task.FromException<InstanceReading>(outage) : Task.FromResult(new InstanceReading(Rows, null));
    }
}

internal sealed class ScriptedInstanceAssembly : IPooledInstanceAssembly
{
    public List<Parts> Built { get; } = [];

    public List<string> Ingestion { get; } = [];

    public Func<Task>? BeforeBuilt { get; set; }

    public Func<PooledPluginFactory>? Factory { get; set; }

    public PooledPluginFactory FactoryOf(Guid instanceId, string pluginTypeId) => Factory!();

    public async Task<AssembledInstance> AssembleAsync(Guid instanceId, InstanceReading reading, PooledPluginFactory? factory, CancellationToken cancellationToken)
    {
        var parts = new Parts(reading.Facts!);
        lock (Built)
        {
            Built.Add(parts);
        }

        if (BeforeBuilt is { } wait)
        {
            await wait();
        }

        return new AssembledInstance(parts.Services, parts.Sink, new Dictionary<string, string>());
    }

    public ValueTask ActivateAsync(Guid instanceId)
    {
        Ingestion.Add("active");
        return ValueTask.CompletedTask;
    }

    public ValueTask RetireAsync(Guid instanceId)
    {
        Ingestion.Add("retired");
        return ValueTask.CompletedTask;
    }

    internal sealed class Parts
    {
        private readonly TaskCompletionSource servicesGone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource sinkGone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Parts(InstanceRowFacts facts)
        {
            Facts = facts;
            Services = (IPluginHostServices)Substitute.For([typeof(IPluginHostServices), typeof(IAsyncDisposable)], []);
            Sink = (IDeviceEventSink)Substitute.For([typeof(IDeviceEventSink), typeof(IAsyncDisposable)], []);
            ((IAsyncDisposable)Services).DisposeAsync().Returns(_ => Gone(servicesGone));
            ((IAsyncDisposable)Sink).DisposeAsync().Returns(_ => Gone(sinkGone));
        }

        public InstanceRowFacts Facts { get; }

        public IPluginHostServices Services { get; }

        public IDeviceEventSink Sink { get; }

        public Task Disposed => Task.WhenAll(servicesGone.Task, sinkGone.Task);

        private static ValueTask Gone(TaskCompletionSource signal)
        {
            signal.SetResult();
            return ValueTask.CompletedTask;
        }
    }
}
