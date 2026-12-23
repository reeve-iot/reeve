using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class OperationRegistry
{
    private readonly Dictionary<string, Func<NativePluginFacts, IReadOnlyList<string>>> answered = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostOperation> handled = new(StringComparer.Ordinal);

    public OperationRegistry(IEnumerable<OperationGroup> groups)
    {
        foreach (var group in groups)
        {
            group.Register(this);
        }
    }

    public IReadOnlyCollection<string> Names => [.. answered.Keys, .. handled.Keys];

    public void Answered(NativeOperation operation, params string[] contracts) =>
        answered.Add(operation.Name, _ => contracts);

    public void Answered(NativeOperation operation, Func<NativePluginFacts, IReadOnlyList<string>> contracts) =>
        answered.Add(operation.Name, contracts);

    public void Handle<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, Func<NativeHost, TRequest, CancellationToken, Task<TResponse>> handler)
        where TRequest : class
        where TResponse : class =>
        handled.Add(operation.Name, new HostOperation(operation, async (host, json, token) =>
        {
            var request = LibraryException.Reading($"The request of {operation.Name}", () => NativeJson.Read<TRequest>(json));
            return NativeJson.Write(await handler(host, request, token).ConfigureAwait(false));
        }));

    public void Handle<TRequest>(NativeOperation<TRequest, Empty> operation, Func<NativeHost, TRequest, CancellationToken, Task> handler)
        where TRequest : class =>
        Handle<TRequest, Empty>(operation, async (host, request, token) =>
        {
            await handler(host, request, token).ConfigureAwait(false);
            return Empty.Value;
        });

    public bool IsAnswered(string operation) => answered.ContainsKey(operation);

    public IReadOnlyList<string> ContractsOf(IEnumerable<string> operations, NativePluginFacts facts)
    {
        var contracts = operations.SelectMany(name => answered[name](facts)).ToHashSet(StringComparer.Ordinal);
        return InstanceContracts.All.Where(contract => contracts.Contains(contract) || (facts.IsOutput && contract == InstanceContracts.Output)).ToArray();
    }

    public async Task<string> RunAsync(NativeHost host, string name, string? request, CancellationToken cancellationToken)
    {
        if (!handled.TryGetValue(name, out var operation))
        {
            throw new NativeFailure(NativeErrorCodes.OperationUnknown, $"This version of Reeve does not know the operation '{name}'.");
        }

        return operation.Declared.Scopes.HasFlag(host.Scope)
            ? await operation.RunAsync(host, request, cancellationToken).ConfigureAwait(false)
            : throw new NativeFailure(NativeErrorCodes.WrongScope, $"The operation {name} cannot be used for {Named(host.Scope)}.");
    }

    private static string Named(NativeScopes scope) => scope switch
    {
        NativeScopes.Instance => "an instance",
        NativeScopes.Type => "the plugin type",
        _ => "a run of a block",
    };

    private sealed record HostOperation(NativeOperation Declared, Func<NativeHost, string?, CancellationToken, Task<string>> RunAsync);
}
