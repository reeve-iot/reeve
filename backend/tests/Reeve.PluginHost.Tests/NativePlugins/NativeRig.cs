using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Python;
using Reeve.PluginHost.Tests.Files;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

internal sealed class NativeRig : IPoolCaller, IHostObservers, IPoolHostObserver, IAsyncDisposable
{
    public const string TypeId = "sonoff";

    public const string PoolId = "garage";

    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static readonly PluginDeclaration Declared = PluginDeclarations.Of(new PluginTypeDescriptor(
        TypeId,
        new PluginFactoryDescriptor("Sonoff", "Switches in the local network", PluginCategory.InputOutput, [], [], [], [], [], false),
        new PluginPartsDescriptor([], [])));

    private static readonly string PluginFile = new NativePluginFile(TypeId, "1.0.0", "plugin", Declared).ToJson();

    private readonly FilesTestDirectory directory = new();
    private readonly ScriptedPluginFiles offered = new();
    private readonly EnvelopeDispatcher backend;
    private readonly PoolPluginFiles files;
    private readonly NativePluginSettings settings;

    public NativeRig(long memoryLimitBytes = 0, string? launcherDirectory = null, PythonRuntime? python = null)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Native plugins run on Linux only.");
        var handlers = new PoolHandlerRegistry();
        offered.Register(handlers);
        handlers.Seal();
        backend = new EnvelopeDispatcher(handlers, TimeProvider.System, Logs.CreateLogger("backend"));
        var prepared = Prepared();
        files = new PoolPluginFiles(prepared, this, TimeProvider.System, Logs.CreateLogger("files"));
        settings = new NativePluginSettings(launcherDirectory ?? Path.GetDirectoryName(NativeTestTools.Launcher)!, memoryLimitBytes) { PoolId = PoolId, Python = python };
        Native = new NativePluginHost(settings, prepared.PluginHomes, files, new LinkedServices(this, null!, null!, new NoReplicas(), new BindingHomes(), Logs), Time);
    }

    public FakeTimeProvider Time { get; } = new();

    public RecordingLoggerFactory Logs { get; } = new();

    public NativePluginHost Native { get; }

    public BlockingCollection<(string Target, string Payload)> HostCalls { get; } = [];

    public string Offer(params (string Name, string Does)[] script) => Offer(PoolBuild.Current, script);

    public string Offer(string libraryBuild, params (string Name, string Does)[] script) => Offer(libraryBuild, PluginFile, script);

    public string OfferPython(string needed, params (string Name, string Does)[] script)
    {
        var file = JsonNode.Parse(PluginFile)!.AsObject();
        file["python"] = JsonNode.Parse(needed);
        return Offer(PoolBuild.Current, file.ToJsonString(), script);
    }

    private string Offer(string libraryBuild, string pluginFile, (string Name, string Does)[] script)
    {
        Dictionary<string, byte[]> build = new()
        {
            ["plugin"] = File.ReadAllBytes(NativeTestTools.Plugin),
            [NativePluginFile.FileName] = Bytes(pluginFile),
            ["on/hello"] = Bytes(Json(new LinkHello(libraryBuild, TypeId, null), LinkJson.Default.LinkHello)),
        };
        foreach (var (name, does) in script)
        {
            build["on/" + name] = Bytes(does);
        }

        return offered.Offer(TypeId, [.. build.Select(static file => (file.Key, file.Value))]);
    }

    public void StartPoolAgain() => Prepared();

    public string OfferBuild(string pluginTypeId, string directory) => offered.OfferDirectory(pluginTypeId, directory);

    public string OfferForeign() => offered.Offer(TypeId, ("Plugin.dll", [1, 2, 3]));

    public static string Json<T>(T value, JsonTypeInfo<T> info) => JsonSerializer.Serialize(value, info);

    public (string Target, string Payload) NextHostCall() =>
        HostCalls.TryTake(out var call, HangGuard) ? call : throw new TimeoutException("The plugin called no host.");

    public async Task<TResponse> CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken) =>
        await AnswerAsync(target, JsonSerializer.SerializeToUtf8Bytes(request, requestInfo), cancellationToken) switch
        {
            EnvelopeOutcome.Ok ok => JsonSerializer.Deserialize(ok.Payload.Span, responseInfo)!,
            var failed => throw ((EnvelopeOutcome.Failed)failed).ToException(),
        };

    public async Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default) =>
        await AnswerAsync(call.Target, call.Payload, cancellationToken) switch
        {
            EnvelopeOutcome.Ok ok => new CallResult.Ok(ok.Payload),
            var failed => new CallResult.Failed(new Fault(((EnvelopeOutcome.Failed)failed).Code, ((EnvelopeOutcome.Failed)failed).Message, ((EnvelopeOutcome.Failed)failed).Data)),
        };

    public Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new LiveReplicas(true, [new LiveReplica("replica-1", "1", null, this)]));

    public PoolEnvelopeRuntime Pool() =>
        PoolEnvelopeRuntime.ForPool(this, Prepared(), TimeProvider.System, Logs, null!, null!, "silo-test", native: settings);

    public async Task PassTimeUntilAsync(Task ended)
    {
        while (await Task.WhenAny(ended, Task.Delay(20)) != ended)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        await ended;
    }

    public async ValueTask DisposeAsync()
    {
        await PassTimeUntilAsync(Native.DisposeAsync().AsTask());
        await files.DisposeAsync();
        directory.Dispose();
    }

    private async Task<EnvelopeOutcome> AnswerAsync(string target, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var outcome = await backend.RunAsync(new PoolRequestContext(target, new Dictionary<string, string>()), payload, null, cancellationToken);
        if (outcome is not EnvelopeOutcome.Failed { Code: PoolCallCodes.TargetUnknown })
        {
            return outcome;
        }

        HostCalls.Add((target, System.Text.Encoding.UTF8.GetString(payload.Span)), cancellationToken);
        return new EnvelopeOutcome.Ok("""{"from":"host"}"""u8.ToArray());
    }

    private static byte[] Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    private PoolFileDirectory Prepared()
    {
        var prepared = PoolFileDirectory.Resolve(PoolId, directory.Root);
        prepared.Prepare();
        return prepared;
    }

    private sealed class NoReplicas : IReplicaView
    {
        public bool Complete => true;

        public IReadOnlyList<HostReplica> Live => [];

        public HostReplica? For(Guid instanceId) => null;
    }
}
