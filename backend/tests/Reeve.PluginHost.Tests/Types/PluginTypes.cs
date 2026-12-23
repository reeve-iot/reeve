using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost.Tests.Types;

internal static class PluginTypes
{
    public static Task<IReadOnlyList<Type>> TypesAsync<T>(this PoolTypeContext context, CancellationToken cancellationToken) =>
        context.Once((typeof(PluginTypes), typeof(T)), ((AssemblyCode)context.Code).TypesOf<T>, cancellationToken);
}
