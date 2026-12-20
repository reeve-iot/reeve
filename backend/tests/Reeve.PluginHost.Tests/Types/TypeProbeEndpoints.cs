using System.Globalization;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost.Tests.Types;

internal sealed class TypeProbeEndpoints : IPoolTypeEndpoints
{
    public const string Probe = "test.type.probe";
    public const string Refusing = "test.type.refusing";
    public const string Park = "test.type.park";
    public const string KnowsInstance = "test.type.knows-instance";
    public const string Factory = "test.type.factory";
    public const string ParkingRegistration = "test.type.parking-registration";
    public const string FlakyRegistration = "test.type.flaky-registration";
    public const string Fault = "test.type.fault";
    public const string Own = "test.type.own";
    public const string OwnLate = "test.type.own-late";
    public const string ParkedRegistration = "test.type.parked-registration";
    public const string Types = "test.type.types";
    public const string ParkedTypes = "test.type.parked-types";
    public const string ViewContract = "test.instance.view-contract";

    private readonly List<object> factories = [];
    private readonly List<object> typeLists = [];
    private readonly List<string> disposed = [];
    private int faultMappings;

    public PoolRig.Hold? Parking { get; set; }

    public PoolRig.Hold? OwnDispose { get; set; }

    public SemaphoreSlim ParksEntered { get; } = new(0);

    public SemaphoreSlim ParkingReadsStarted { get; } = new(0);

    public TaskCompletionSource ParkingReadEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int FaultMappings => Volatile.Read(ref faultMappings);

    public IReadOnlyList<string> Disposed
    {
        get
        {
            lock (disposed)
            {
                return [.. disposed];
            }
        }
    }

    public void Register(IPoolHandlers handlers, PoolTypeHost types, PoolInstanceHost instances)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var answer = TypeProbeJson.Default.ProbeAnswer;
        types.Handle(handlers, Probe, empty, answer, async (scope, _, token) =>
            new ProbeAnswer((string)(await scope.Type.RegistrationsAsync<IServiceProvider>(token)).Single().GetService(typeof(string))!));
        types.Handle(handlers, Refusing, empty, answer, async (scope, _, token) =>
            new ProbeAnswer((await scope.Type.RegistrationsAsync<IComparable>(token)).Count.ToString(CultureInfo.InvariantCulture)));
        types.Handle(handlers, ParkingRegistration, empty, answer, async (scope, _, token) =>
        {
            ParkingReadsStarted.Release();
            try
            {
                return new ProbeAnswer((await scope.Type.RegistrationsAsync<IFormatProvider>(token)).Count.ToString(CultureInfo.InvariantCulture));
            }
            finally
            {
                ParkingReadEnded.TrySetResult();
            }
        });
        types.Handle(handlers, FlakyRegistration, empty, answer, async (scope, _, token) =>
            new ProbeAnswer((await scope.Type.RegistrationsAsync<ICustomFormatter>(token)).Count.ToString(CultureInfo.InvariantCulture)));
        types.Handle(handlers, KnowsInstance, PoolPluginJson.Default.InstanceRef, answer, (_, request, _) =>
            Task.FromResult(new ProbeAnswer(instances.InstanceIds.Contains(request.InstanceId).ToString())));
        types.Handle(handlers, Factory, empty, answer, async (scope, _, token) =>
        {
            var factory = await scope.Type.FactoryAsync(token);
            lock (factories)
            {
                var index = factories.FindIndex(known => ReferenceEquals(known, factory));
                if (index < 0)
                {
                    factories.Add(factory);
                    index = factories.Count - 1;
                }

                return new ProbeAnswer(index.ToString(CultureInfo.InvariantCulture));
            }
        });
        types.Handle(handlers, Park, empty, empty, async (_, _, _) =>
        {
            ParksEntered.Release();
            await Parking!.PassAsync();
            return new PoolEmpty();
        });
        types.Handle(
            handlers,
            Fault,
            empty,
            empty,
            (_, _, _) => throw new InvalidOperationException("boom"),
            exception =>
            {
                Interlocked.Increment(ref faultMappings);
                return exception is InvalidOperationException ? new PoolCallException("mapped_code", "mapped " + exception.Message) : null;
            });
        types.Handle(handlers, Own, answer, empty, async (scope, request, _) =>
        {
            await scope.OwnAsync(new OwnedProbe(request.Text, scope.HostServices, disposed, () => OwnDispose));
            return new PoolEmpty();
        });
        types.Handle(handlers, OwnLate, empty, answer, async (scope, _, _) =>
        {
            await Parking!.PassAsync();
            try
            {
                await scope.OwnAsync(new GatedOwned(OwnDispose!));
                return new ProbeAnswer("owned");
            }
            catch (ObjectDisposedException)
            {
                return new ProbeAnswer("refused");
            }
        });
        handlers.Handle(ViewContract, PoolPluginJson.Default.InstanceRef, answer, (request, _, _) =>
            Task.FromResult(new ProbeAnswer(instances.ContractOf<IPluginViewProvider>(request.InstanceId).GetType().Name)));
        types.Handle(handlers, Types, empty, answer, async (scope, _, token) => TypesAnswer(await scope.Type.TypesAsync<ISystemAlertSubscriber>(token)));
        types.Handle(handlers, ParkedTypes, empty, answer, async (scope, _, token) =>
        {
            await Parking!.PassAsync();
            return TypesAnswer(await scope.Type.TypesAsync<ICustomFormatter>(token));
        });
        types.Handle(handlers, ParkedRegistration, empty, answer, async (scope, _, token) =>
        {
            await Parking!.PassAsync();
            return new ProbeAnswer((await scope.Type.RegistrationsAsync<IFormatProvider>(token)).Count.ToString(CultureInfo.InvariantCulture));
        });
    }

    private ProbeAnswer TypesAnswer(IReadOnlyList<Type> found)
    {
        lock (typeLists)
        {
            var index = typeLists.FindIndex(known => ReferenceEquals(known, found));
            if (index < 0)
            {
                typeLists.Add(found);
                index = typeLists.Count - 1;
            }

            return new ProbeAnswer(string.Join(",", found.Select(type => type.FullName)) + ":" + index.ToString(CultureInfo.InvariantCulture));
        }
    }

    private sealed class GatedOwned(PoolRig.Hold gate) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await gate.PassAsync();
    }

    private sealed class OwnedProbe(string name, PoolHostServices services, List<string> disposed, Func<PoolRig.Hold?> gate) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            lock (disposed)
            {
                disposed.Add(name);
            }

            if (name == "gated")
            {
                await gate()!.PassAsync();
            }

            if (name.StartsWith("host", StringComparison.Ordinal))
            {
                await services.AuditSink.WriteAsync("owned-" + name, "type");
            }

            if (name.StartsWith("throw", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("dispose refused");
            }
        }
    }
}

internal sealed record ProbeAnswer(string Text);

[JsonSerializable(typeof(ProbeAnswer))]
internal sealed partial class TypeProbeJson : JsonSerializerContext;
