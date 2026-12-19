using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Tests.Shared;

internal sealed class InertFileLists : IPluginFileLists
{
    public const string Unprepared = "inert-unprepared-digest";

    public static InertFileLists Instance { get; } = new();

    public ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new PluginFileList(Unprepared, assemblyPath, []));
}
