using ReeveWorkflow.Abstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Acme.MyPlugin.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void PluginLoadsAndImplementsPrimaryInterface()
    {
        var dllPath = PluginDllLocator.Resolve(typeof(MyPluginFactory).Assembly);
        using var harness = new PluginHarnessSync();
        var factory = harness.LoadInstance<IWorkflowBlockFactory>(dllPath);

        Assert.Equal("acme-my-plugin", factory.BlockTypeId);

        var plugin = factory.Create();
        Assert.IsAssignableFrom<IWorkflowBlockPlugin>(plugin);
    }

    private sealed class PluginHarnessSync : IDisposable
    {
        private readonly PluginHarness inner = new();
        public T LoadInstance<T>(string path) where T : class => inner.LoadInstance<T>(path);
        public void Dispose() => inner.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

internal static class PluginDllLocator
{
    public static string Resolve(System.Reflection.Assembly pluginAssembly)
    {
        var dllName = pluginAssembly.GetName().Name + ".dll";

        var testOutput = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var tfm = testOutput.Name;
        var config = testOutput.Parent!.Name;
        var projectRoot = testOutput.Parent!.Parent!.Parent!.Parent!;

        var ownBin = Path.Combine(projectRoot.FullName, "bin", config, tfm, dllName);
        if (File.Exists(ownBin))
        {
            return ownBin;
        }

        return Path.Combine(AppContext.BaseDirectory, dllName);
    }
}
