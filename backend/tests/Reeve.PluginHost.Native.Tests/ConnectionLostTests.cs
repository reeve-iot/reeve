using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginNative;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class ConnectionLostTests : IAsyncLifetime
{
    private static readonly ConcurrentDictionary<nint, ConcurrentQueue<string>> Told = new();
    private static long made;

    private readonly PoolHostServices services;
    private readonly NativeType type;
    private readonly NativePlugin plugin;

    public ConnectionLostTests()
    {
        var host = new SuiteServices(() => throw new InvalidOperationException());
        var grant = new ScopeGrant(Side.PluginTypeId, string.Empty, "sha", "replica-a", [], true, [], 0, [HostFacades.ConnectionOwnership], null, 10_000, null);
        services = new PoolHostServices(new HostCallIdentity(Side.InstanceId, Side.BindingId, "the instance", true), grant, host, host, TimeProvider.System, host);
        type = NativeType.Open(Table(), new NativePluginFile(Side.PluginTypeId, "1.0.0", "plugin", new PluginDeclaration(PluginDeclarationSchema.Current, null, new PluginPartsDescriptor([], []))), OperationGroups.All, host);
        plugin = new NativePlugin(type, Side.InstanceId, new Dictionary<string, string>(), services);
    }

    public async ValueTask InitializeAsync() => await plugin.StartAsync(CancellationToken.None);

    [Fact]
    public async Task A_plugin_is_told_which_connection_it_lost()
    {
        await AskAsync("connection.acquire", "gateway");
        await AskAsync("connection.acquire", "other");
        await AskAsync("connection.release", "other");

        await services.DisposeAsync();

        (await ToldAsync()).Should().Equal("gateway");
    }

    [Fact]
    public async Task An_instance_that_stops_is_not_told()
    {
        await AskAsync("connection.acquire", "gateway");

        await plugin.StopAsync(CancellationToken.None);
        await services.DisposeAsync();

        (await ToldAsync()).Should().BeEmpty();
    }

    public async ValueTask DisposeAsync()
    {
        await plugin.DisposeAsync();
        await services.DisposeAsync();
    }

    private async Task<IEnumerable<string>> ToldAsync()
    {
        var told = Told[plugin.Instance];
        await plugin.DisposeAsync();
        return told;
    }

    private Task AskAsync(string operation, string resourceId) =>
        type.Operations.RunAsync(plugin.Host, operation, NativeJson.Write(new ConnectionResourceRequest(resourceId)), CancellationToken.None);

    private static unsafe PluginTable Table()
    {
        using var id = new Utf8(Side.PluginTypeId);
        using var lost = new Utf8(NativeOperations.ConnectionLost.Name);
        var operations = stackalloc byte*[] { lost.Pointer, null };
        var plugin = new ReevePlugin
        {
            StructSize = (uint)sizeof(ReevePlugin),
            PluginTypeId = id.Pointer,
            Operations = operations,
            Create = &Create,
            Start = &Done,
            Stop = &Done,
            Destroy = &Destroy,
            Call = &Call,
        };
        return PluginTable.Read(&plugin);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Create(void* user, nint host, byte* config, void** instance)
    {
        var id = (nint)Interlocked.Increment(ref made);
        Told[id] = new ConcurrentQueue<string>();
        *instance = (void*)id;
        return NativeStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Done(void* instance, nint reply) => NativeReply.TrySettle(reply, new NativeAnswer("{}", null));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Destroy(void* instance)
    {
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Call(void* user, void* instance, nint host, byte* operation, byte* request, nint reply)
    {
        using var asked = JsonDocument.Parse(Utf8.Read(request, "request"));
        Told[(nint)instance].Enqueue(asked.RootElement.GetProperty("resourceId").GetString()!);
        NativeReply.TrySettle(reply, new NativeAnswer("{}", null));
    }
}
