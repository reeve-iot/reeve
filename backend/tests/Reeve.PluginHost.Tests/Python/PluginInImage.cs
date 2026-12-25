using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.NativePlugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

internal sealed class PluginInImage : IAsyncDisposable
{
    private const string NativeDirectory = "/app/native";

    private readonly NativeRig rig;
    private readonly PoolEnvelopeRuntime pool;
    private readonly Guid instanceId = Guid.NewGuid();

    private PluginInImage(PythonRuntime python)
    {
        rig = new NativeRig(NativePluginSettings.Default.MemoryLimitBytes, NativeDirectory, python);
        pool = rig.Pool();
    }

    public PluginHealthReport Health { get; private set; } = null!;

    public IEnumerable<(string Target, string Payload)> HostCalls => rig.HostCalls;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<PluginInImage> StartAsync(string pluginTypeId, string build, PythonRuntime python, Dictionary<string, string> configuration)
    {
        await python.InstallationAsync();
        var plugin = new PluginInImage(python);
        try
        {
            await plugin.StartAsync(pluginTypeId, build, configuration);
            return plugin;
        }
        catch
        {
            await plugin.DisposeAsync();
            throw;
        }
    }

    public async Task CommandAsync(string deviceSourceId, DeviceCommand command)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new TypedCommandRequest(instanceId, deviceSourceId, command), PoolPluginJson.Default.TypedCommandRequest);
        (await pool.CallInstanceAsync(instanceId, new PoolCall(InputTargets.TypedCommand, request, null, TimeSpan.FromSeconds(30)), Token)).Should().BeOfType<CallResult.Ok>();
    }

    public async ValueTask DisposeAsync()
    {
        await pool.DisposeAsync();
        await rig.DisposeAsync();
    }

    private async Task StartAsync(string pluginTypeId, string build, Dictionary<string, string> configuration)
    {
        var grant = new ScopeGrant(pluginTypeId, "python-plugin", string.Empty, "replica-1", [], true, [], 2, [], null, 100, rig.OfferBuild(pluginTypeId, build));
        await pool.Lifecycle.Instances.CreateAsync(new CreateInstanceRequest(instanceId, Guid.NewGuid(), configuration, grant), Token);
        Health = await pool.Lifecycle.Instances.StartAsync(instanceId, Token);
    }
}
