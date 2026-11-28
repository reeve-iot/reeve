using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Acme.MyPlugin.Tests;

public sealed class SmokeTests
{
    [Fact]
    public async Task PluginLoadsAndImplementsPrimaryInterface()
    {
        var dllPath = PluginDllLocator.Resolve(typeof(MyPluginFactory).Assembly);
        await using var harness = new PluginHarness();
        var factory = harness.LoadInstance<ITriggerPluginFactory>(dllPath);

        Assert.Equal("acme-my-plugin", factory.TriggerTypeId);

        await using var plugin = factory.Create(new Dictionary<string, string>());
        Assert.IsAssignableFrom<ITriggerPlugin>(plugin);
        await Task.CompletedTask;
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
