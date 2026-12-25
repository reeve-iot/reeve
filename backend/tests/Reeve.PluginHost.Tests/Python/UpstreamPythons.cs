using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Protocol.Python;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

public sealed class UpstreamPythons : IAsyncLifetime
{
    private readonly FilesTestDirectory directory = new();
    private readonly ConcurrentDictionary<string, PythonRuntime> runtimes = new(StringComparer.Ordinal);

    internal static IEnumerable<PythonChoice> Versions => PythonChoice.All.Where(static choice => choice.Name == choice.Minor?.ToString());

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var runtime in runtimes.Values)
        {
            await runtime.DisposeAsync();
        }

        directory.Dispose();
    }

    internal PythonRuntime Of(string version) => runtimes.GetOrAdd(version, name =>
        PythonRuntime.Of(new PythonSettings(PythonChoice.Find(name), new PythonSource(null), directory.Combine(name)), TimeProvider.System, NullLogger.Instance, CancellationToken.None)!);
}
