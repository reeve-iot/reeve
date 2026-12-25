using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginNative;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed record ScriptedCall(string Name, nint Host, JsonElement Request, nint Reply)
{
    public void Answer(string? json = null) => NativeReply.TrySettle(Reply, new NativeAnswer(json, null));

    public void Fail(string message, string code = NativeErrorCodes.Failed) => NativeReply.TrySettle(Reply, new NativeAnswer(null, new NativeError(code, message)));
}

internal sealed class ScriptedPlugin
{
    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly ConcurrentDictionary<nint, ScriptedPlugin> Made = new();
    private static long last;

    private readonly Channel<ScriptedCall> calls = Channel.CreateUnbounded<ScriptedCall>();
    private readonly nint id = (nint)Interlocked.Increment(ref last);

    public ScriptedPlugin(string[] operations, PluginPartsDescriptor? parts = null)
    {
        Made[id] = this;
        Host = new SuiteServices(() => throw new InvalidOperationException());
        Services = ServicesOf(true);
        var file = new NativePluginFile(Side.PluginTypeId, "1.0.0", "plugin", new PluginDeclaration(PluginDeclarationSchema.Current, null, parts ?? new PluginPartsDescriptor([], [])));
        Type = NativeType.Open(Table(id, operations), file, OperationGroups.All, Host, Time);
    }

    public SuiteServices Host { get; }

    public FakeTimeProvider Time { get; } = new();

    public NativeType Type { get; }

    public PoolHostServices Services { get; }

    public int Unread => calls.Reader.Count;

    public NativePlugin Create() => new(Type, Side.InstanceId, new Dictionary<string, string>(), Services);

    public PoolHostServices ServicesOf(bool forInstance) => new(
        new HostCallIdentity(Side.InstanceId, Side.BindingId, "the instance", forInstance),
        new ScopeGrant(Side.PluginTypeId, string.Empty, "sha", "replica-a", [PluginAbstractions.PluginPermissions.DevicesRead], true, [], 0, [HostFacades.ConnectionOwnership, HostFacades.DevicesRead], null, 10_000, null),
        Host,
        Host,
        TimeProvider.System,
        Host);

    public async Task<ScriptedCall> NextAsync(string name)
    {
        var call = await calls.Reader.ReadAsync().AsTask().WaitAsync(HangGuard);
        return call.Name == name ? call : throw new InvalidOperationException($"The plugin was asked {call.Name}, not {name}.");
    }

    private static unsafe PluginTable Table(nint id, string[] operations)
    {
        var names = stackalloc byte*[operations.Length + 1];
        for (var index = 0; index < operations.Length; index++)
        {
            names[index] = Text(operations[index]);
        }

        names[operations.Length] = null;
        var plugin = new ReevePlugin
        {
            StructSize = (uint)sizeof(ReevePlugin),
            PluginTypeId = Text(Side.PluginTypeId),
            Operations = names,
            FactsJson = operations.Contains(NativeOperations.RepairFlowStart.Name) ? Text("""{"repairFlowIds":["reconnect"]}""") : null,
            User = (void*)id,
            Create = &Create,
            Start = &Start,
            Stop = &Stop,
            Destroy = &Destroy,
            Call = &Call,
        };
        return PluginTable.Read(&plugin);
    }

    private static unsafe byte* Text(string value) => (byte*)Marshal.StringToCoTaskMemUTF8(value);

    private static void Take(nint id, string name, nint host, JsonElement request, nint reply) =>
        Made[id].calls.Writer.TryWrite(new ScriptedCall(name, host, request, reply));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Create(void* user, nint host, byte* config, void** instance)
    {
        *instance = user;
        return NativeStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Start(void* instance, nint reply) => Take((nint)instance, "start", 0, default, reply);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Stop(void* instance, nint reply) => Take((nint)instance, "stop", 0, default, reply);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Destroy(void* instance) => Take((nint)instance, "destroy", 0, default, 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Call(void* user, void* instance, nint host, byte* operation, byte* request, nint reply) =>
        Take((nint)user, Utf8.Read(operation, "operation"), host, JsonElement.Parse(Utf8.Read(request, "request")), reply);
}
