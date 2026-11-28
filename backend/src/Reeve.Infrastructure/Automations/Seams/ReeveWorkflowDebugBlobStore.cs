using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using ReeveWorkflow.Debug;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class ReeveWorkflowDebugBlobStore(IServiceScopeFactory scopeFactory) : IWorkflowDebugBlobStore
{
    private const string Subsystem = "workflow-debug";

    public async Task PutBytesAsync(string key, byte[] content, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        await Storage(scope).PutBytesAsync(key, content, options: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        return await Storage(scope).GetBytesAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        await Storage(scope).DeleteAsync(key, cancellationToken).ConfigureAwait(false);
    }

    private static IObjectStorage Storage(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore(Subsystem);
}
