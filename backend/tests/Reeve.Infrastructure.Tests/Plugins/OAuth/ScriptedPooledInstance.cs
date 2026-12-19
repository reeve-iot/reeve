using System.Text.Json.Serialization.Metadata;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

internal sealed class ScriptedPooledInstance
{
    private readonly object gate = new();
    private Func<CancellationToken, Task<OAuthRefreshContextAnswer>> answer = _ => Task.FromResult(new OAuthRefreshContextAnswer(null));
    private readonly List<string> targets = [];

    public ScriptedPooledInstance(Guid instanceId)
    {
        InstanceId = instanceId;
        Instance = Substitute.For<IPooledInstance>();
        Instance.CallAsync(
                Arg.Any<string>(),
                Arg.Any<InstanceRef>(),
                Arg.Any<JsonTypeInfo<InstanceRef>>(),
                Arg.Any<JsonTypeInfo<OAuthRefreshContextAnswer>>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Func<CancellationToken, Task<OAuthRefreshContextAnswer>> current;
                lock (gate)
                {
                    targets.Add(call.ArgAt<string>(0));
                    current = answer;
                }

                return current(call.ArgAt<CancellationToken>(5));
            });
    }

    public Guid InstanceId { get; }

    public IPooledInstance Instance { get; }

    public IReadOnlyList<string> Targets
    {
        get
        {
            lock (gate)
            {
                return [.. targets];
            }
        }
    }

    public void Answers(OAuthRefreshContextAnswer next) => Script(_ => Task.FromResult(next));

    public void Fails(Exception failure) => Script(_ => Task.FromException<OAuthRefreshContextAnswer>(failure));

    public void Script(Func<CancellationToken, Task<OAuthRefreshContextAnswer>> next)
    {
        lock (gate)
        {
            answer = next;
        }
    }
}
