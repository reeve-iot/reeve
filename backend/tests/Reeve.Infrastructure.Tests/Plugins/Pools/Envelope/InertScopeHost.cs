using Reeve.PluginHost.Envelope;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class InertScopeHost : IScopeHost
{
    public static readonly InertScopeHost Instance = new();

    public Task<ReadOnlyMemory<byte>> OpenAsync(ReadOnlyMemory<byte> opening, bool describe, CancellationToken cancellationToken) =>
        Task.FromResult(ReadOnlyMemory<byte>.Empty);

    public Task CloseAsync(Guid bindingId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task ReleaseAsync(string pluginTypeId, CancellationToken cancellationToken) => Task.CompletedTask;
}
