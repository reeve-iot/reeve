using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

internal sealed class PoolTypeContext(string pluginTypeId, string assemblySha256, string? filesDigest, IPluginCode code, IPoolTypeClaims claims)
{
    private static readonly object FactoryKey = new();
    private static readonly object SubscribersKey = new();

    private readonly Lock gate = new();
    private readonly Dictionary<object, Task> constructions = [];

    public string PluginTypeId => pluginTypeId;

    internal IPluginCode Code => code;

    public string AssemblySha256 => assemblySha256;

    public bool ServesBuildOf(ScopeGrant grant) =>
        string.Equals(assemblySha256, grant.AssemblySha256, StringComparison.Ordinal)
        && string.Equals(filesDigest, grant.FilesDigest, StringComparison.Ordinal);

    internal int Claims { get; set; }

    internal bool Superseded { get; set; }

    internal bool Detached { get; set; }

    public Task<IReadOnlyList<T>> RegistrationsAsync<T>(CancellationToken cancellationToken)
        where T : class =>
        Once<IReadOnlyList<T>>(
            typeof(T),
            code.Registrations<T>,
            cancellationToken);

    public Task<IReadOnlyList<PluginAlertSubscriber>> AlertSubscribersAsync(CancellationToken cancellationToken) =>
        Once(SubscribersKey, code.AlertSubscribers, cancellationToken);

    public Task<IPluginFactory> FactoryAsync(CancellationToken cancellationToken) =>
        Once(FactoryKey, () => code.Factory(pluginTypeId), cancellationToken);

    internal void Retire() => code.Retire();

    internal Task<TResult> Once<TResult>(object key, Func<TResult> create, CancellationToken cancellationToken)
    {
        Task<TResult> construction;
        lock (gate)
        {
            if (constructions.TryGetValue(key, out var known))
            {
                construction = (Task<TResult>)known;
            }
            else
            {
                if (!claims.TryClaim(this))
                {
                    return Task.FromException<TResult>(new PoolCallException(PluginCallCodes.InstanceUnknown, $"The plugin type {pluginTypeId} is no longer loaded in this pool."));
                }

                construction = PluginCalls.Observed(Task.Run(() => Construct(key, create), CancellationToken.None));
                constructions.Add(key, construction);
            }
        }

        return construction.WaitAsync(cancellationToken);
    }

    private TResult Construct<TResult>(object key, Func<TResult> create)
    {
        try
        {
            return create();
        }
        catch
        {
            lock (gate)
            {
                constructions.Remove(key);
            }

            throw;
        }
        finally
        {
            claims.Release(this);
        }
    }
}
