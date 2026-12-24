using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginNative;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class ManagedPlugin : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<nint, ManagedPlugin> Known = new();
    private static long lastId;

    private readonly nint id = (nint)Interlocked.Increment(ref lastId);
    private readonly ConcurrentQueue<string> events = new();
    private readonly PoolHostServices services;

    public ManagedPlugin(params string[] operations)
    {
        Known[id] = this;
        Operations = operations;
        var host = new SuiteServices(() => throw new InvalidOperationException());
        var grant = new ScopeGrant(Side.PluginTypeId, string.Empty, "sha", "replica-a", [], true, [], 0, [], null, 10_000, null);
        services = new PoolHostServices(new HostCallIdentity(Side.InstanceId, Side.BindingId, "the instance", true), grant, host, host, TimeProvider.System, host);
        Host = host;
    }

    public SuiteServices Host { get; }

    public string[] Operations { get; }

    public string? Facts { get; init; }

    public FakeTimeProvider Clock { get; } = new();

    public Action<nint> OnStart { get; init; } = Accept;

    public Action<nint> OnStop { get; init; } = Accept;

    public Action<string, nint, nint> OnCall { get; init; } = (_, _, reply) => Accept(reply);

    public IReadOnlyList<string> Events => [.. events];

    public static void Accept(nint reply) => NativeReply.TrySettle(reply, new NativeAnswer("{}", null));

    public static void Refuse(nint reply) => NativeReply.TrySettle(reply, new NativeAnswer(null, new NativeError(NativeErrorCodes.InvalidOperation, "refused")));

    public NativePlugin Create() => new(Open(), Side.InstanceId, new Dictionary<string, string>(), services);

    public unsafe NativeType Open()
    {
        using var pluginTypeId = new Utf8(Side.PluginTypeId);
        using var facts = new Utf8(Facts ?? "{}");
        var operations = stackalloc byte*[Operations.Length + 1];
        for (var index = 0; index < Operations.Length; index++)
        {
            operations[index] = Utf8.Copy(Operations[index]);
        }

        operations[Operations.Length] = null;
        var plugin = new ReevePlugin
        {
            StructSize = (uint)sizeof(ReevePlugin),
            PluginTypeId = pluginTypeId.Pointer,
            Operations = operations,
            FactsJson = facts.Pointer,
            User = (void*)id,
            Create = &Made,
            Start = &Started,
            Stop = &Stopped,
            Destroy = &Destroyed,
            Call = &Called,
        };
        var file = new NativePluginFile(Side.PluginTypeId, "1.0.0", "plugin", new PluginDeclaration(PluginDeclarationSchema.Current, null, new PluginPartsDescriptor([], [])));
        try
        {
            return NativeType.Open(PluginTable.Read(&plugin), file, OperationGroups.All, Host, Clock);
        }
        finally
        {
            for (var index = 0; index < Operations.Length; index++)
            {
                Utf8.Free(operations[index]);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Known.TryRemove(id, out _);
        return services.DisposeAsync();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Made(void* user, nint host, byte* config, void** instance)
    {
        *instance = user;
        return NativeStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Started(void* instance, nint reply) => Of(instance, "start").OnStart(reply);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Stopped(void* instance, nint reply) => Of(instance, "stop").OnStop(reply);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Destroyed(void* instance) => Of(instance, "destroy");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Called(void* user, void* instance, nint host, byte* operation, byte* request, nint reply)
    {
        var name = Utf8.Read(operation, "operation");
        var plugin = Of(user, name);
        plugin.OnCall(name, host, reply);
        plugin.events.Enqueue($"{name} returned");
    }

    private static unsafe ManagedPlugin Of(void* id, string happened)
    {
        var plugin = Known[(nint)id];
        plugin.events.Enqueue(happened);
        return plugin;
    }
}
