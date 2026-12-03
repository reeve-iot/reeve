using System.Text.Json.Serialization;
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

    private readonly List<object> factories = [];

    public PoolRig.Hold? Parking { get; set; }

    public void Register(PoolSession session, PoolTypeHost types, PoolInstanceHost instances)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var answer = TypeProbeJson.Default.ProbeAnswer;
        types.Handle(session, Probe, empty, answer, (scope, _, _) =>
            Task.FromResult(new ProbeAnswer((string)scope.Type.Registrations<IServiceProvider>().Single().GetService(typeof(string))!)));
        types.Handle(session, Refusing, empty, answer, (scope, _, _) =>
            Task.FromResult(new ProbeAnswer(scope.Type.Registrations<IComparable>().Count.ToString())));
        types.Handle(session, KnowsInstance, PoolPluginJson.Default.InstanceRef, answer, (_, request, _) =>
            Task.FromResult(new ProbeAnswer(instances.InstanceIds.Contains(request.InstanceId).ToString())));
        types.Handle(session, Factory, empty, answer, (scope, _, _) =>
        {
            var factory = scope.Type.Factory;
            lock (factories)
            {
                var index = factories.FindIndex(known => ReferenceEquals(known, factory));
                if (index < 0)
                {
                    factories.Add(factory);
                    index = factories.Count - 1;
                }

                return Task.FromResult(new ProbeAnswer(index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
        });
        types.Handle(session, Park, empty, empty, async (_, _, _) =>
        {
            await Parking!.PassAsync();
            return new PoolEmpty();
        });
    }
}

internal sealed record ProbeAnswer(string Text);

[JsonSerializable(typeof(ProbeAnswer))]
internal sealed partial class TypeProbeJson : JsonSerializerContext;
