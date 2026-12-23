using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Loading;

namespace Reeve.PluginHost.Loading;

internal sealed class AssemblyBuilds(PoolPluginFiles files, ILoggerFactory loggerFactory) : IPluginBuilds
{
    private readonly PluginTypeDescriber describer = new(loggerFactory.CreateLogger<PluginTypeDescriber>());

    internal Action<PluginLoadContext>? ContextCreated { get; init; }

    public async Task<IPluginBuild> EnsureAsync(string pluginTypeId, string? filesDigest, CancellationToken cancellationToken, string? home = null) =>
        new AssemblyBuild(await files.EnsureAsync(pluginTypeId, filesDigest, cancellationToken, home).ConfigureAwait(false), describer, ContextCreated);

    private sealed class AssemblyBuild(FetchedBuild build, PluginTypeDescriber describer, Action<PluginLoadContext>? contextCreated) : IPluginBuild
    {
        public PluginTypeDescriptor Describe(string entryPath, string pluginTypeId) =>
            PoolLoadFailures.Translate(() => describer.Describe(PathOf(entryPath), pluginTypeId));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public IPluginCode Open(string entryPath, string name, ILogger logger)
        {
            PluginLoadContext? context = null;
            try
            {
                var assemblyPath = PathOf(entryPath);
                context = PoolFactoryScan.Open(assemblyPath, name);
                contextCreated?.Invoke(context);
                var assembly = PoolFactoryScan.LoadAssembly(context, assemblyPath);
                PoolFactoryScan.ReportPartialLoad(assembly, logger);
                return new AssemblyCode(assembly, context);
            }
            catch (PoolCallException exception) when (PoolFactoryScan.LogIfNotLoadable(exception, logger))
            {
                throw;
            }
            catch
            {
                context?.Retire();
                throw;
            }
        }

        private string PathOf(string entryPath)
        {
            build.Check();
            return build.PathOf(entryPath);
        }
    }
}
