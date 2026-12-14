using System.Collections.Concurrent;
using Reeve.PluginHost.Files;
using Reeve.PluginPackaging.Declarations;
using Microsoft.Extensions.Logging;
using Reeve.PluginPackaging.Loading;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Tests.Files;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Types;
using Reeve.PluginHost.Types;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests;

internal sealed class PoolRig : IAsyncDisposable
{
    public const string ReplicaId = "replica-1";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<object> recorded = [];
    private readonly List<(Func<bool> Condition, TaskCompletionSource Signal)> waiting = [];
    private readonly List<ProbeFile> probes = [];
    private readonly List<string?> lanes = [];
    private readonly List<string> gates = [];
    private readonly HashSet<Guid> hungInstances = [];
    private readonly FilesTestDirectory filesRoot = new();
    private readonly PoolFileDirectory filesDirectory;
    private bool plugsHang;
    private Hold? heldDeviceEvents;
    private Hold? heldLogs;

    private PoolRig(Action<PluginLoadContext>? contextCreated, PoolSessionOptions? sessionOptions, Action<PluginLoadContext>? typeContextCreated, Action<string, string>? typeContextRetired)
    {
        Pair = new SessionPair(sessionOptions);
        HostTime = new ObservedTimeProvider();
        Caller = new GatedPoolCaller(Pair.B, Pair.TimeB);
        filesDirectory = PoolFileDirectory.Resolve("rig", filesRoot.Root);
        filesDirectory.Prepare();
        PluginFiles = new PoolPluginFiles(filesDirectory, Caller, HostTime, Logs.CreateLogger<PoolPluginFiles>());
        Host = new PoolInstanceHost(Caller, PluginFiles, HostTime, Logs) { ContextCreated = contextCreated };
        Host.Register(Pair.B);
        Types = new PoolTypeHost(Caller, PluginFiles, Host, HostTime, Logs) { ContextCreated = typeContextCreated, ContextRetired = typeContextRetired };
        Types.Register(Pair.B);
        foreach (var endpoints in PoolEndpointSets.All)
        {
            endpoints.Register(Pair.B, Host);
        }

        foreach (var endpoints in PoolEndpointSets.Types)
        {
            endpoints.Register(Pair.B, Types, Host);
        }

        TypeProbe.Register(Pair.B, Types, Host);
        RegisterBackend();
        RegisterSignals();
    }

    public SessionPair Pair { get; }
    public RecordingLoggerFactory Logs { get; } = new();
    public ObservedTimeProvider HostTime { get; }
    public GatedPoolCaller Caller { get; }
    public PoolInstanceHost Host { get; }
    public PoolTypeHost Types { get; }
    public TypeProbeEndpoints TypeProbe { get; } = new();
    public ScriptedPluginFiles Files { get; } = new();
    public PoolPluginFiles PluginFiles { get; }
    public string PoolFilesPath => filesDirectory.Path;
    public static string BuildEntry => "PluginForPool.dll";
    public Func<CameraSignalRequest, string?> SignalRefusal { get; set; } = _ => null;

    public static async Task<PoolRig> StartAsync(
        Action<PluginLoadContext>? contextCreated = null,
        PoolSessionOptions? sessionOptions = null,
        Action<PoolRig>? beforeStart = null,
        Action<PluginLoadContext>? typeContextCreated = null,
        Action<string, string>? typeContextRetired = null)
    {
        var rig = new PoolRig(contextCreated, sessionOptions, typeContextCreated, typeContextRetired);
        beforeStart?.Invoke(rig);
        await rig.Pair.StartAsync();
        return rig;
    }

    public static LoadedLocations RecordLoadedLocations() => new();

    public void OfferFixtureBuild(string pluginTypeId, string digest) => Files.OfferFixtureBuild(pluginTypeId, digest);

    public static CreateInstanceRequest WithBuild(CreateInstanceRequest request, string digest) =>
        request with { Grant = request.Grant with { AssemblyPath = BuildEntry, FilesDigest = digest } };

    public Task<PluginTypeDescriptor> DescribeAsync(DescribeTypeRequest request, CancellationToken cancellationToken = default) =>
        CallAsync(LifecycleTargets.Describe, PreparedDescribe(request), PoolPluginJson.Default.DescribeTypeRequest, PoolPluginJson.Default.PluginTypeDescriptor, null, cancellationToken);

    private DescribeTypeRequest PreparedDescribe(DescribeTypeRequest request)
    {
        if (request.FilesDigest is not null || !Path.IsPathRooted(request.AssemblyPath) || !File.Exists(request.AssemblyPath))
        {
            return request;
        }

        var (entry, digest) = Files.OfferBuildOf(request.PluginTypeId, request.AssemblyPath);
        return request with { AssemblyPath = entry, FilesDigest = digest };
    }

    public ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    public CreateInstanceRequest CreateRequest(Guid instanceId, ProbeFile? probe = null, params (string Key, string Value)[] config)
    {
        config = PoolFixtureGates.WithStartGate(config, () => Path.Combine(Path.GetDirectoryName((probe ?? NewProbe()).Path)!, $"start-{instanceId:N}.gate"));
        var values = config.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (config.Any(PoolFixtureGates.Hangs))
        {
            plugsHang = true;
            hungInstances.Add(instanceId);
        }

        gates.AddRange(PoolFixtureGates.PathsIn(config));
        if (probe is not null)
        {
            values["probe"] = probe.Path;
        }

        return new CreateInstanceRequest(instanceId, Guid.NewGuid(), values, new ScopeGrant("pool-fixture", PoolFixtureAssemblies.PathOf("PluginForPool"), "sha", ReplicaId, [], true, [], 0, [], null, 10_000, null));
    }

    public Task<CreateInstanceResponse> CreateAsync(CreateInstanceRequest request, CancellationToken cancellationToken = default) =>
        CallAsync(LifecycleTargets.Create, request with { Grant = Files.Prepared(request.Grant) }, PoolPluginJson.Default.CreateInstanceRequest, PoolPluginJson.Default.CreateInstanceResponse, null, cancellationToken);

    public async Task<PluginHealthReport> StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        (await StartWithMenuAsync(instanceId, cancellationToken)).Health;

    public Task<StartInstanceResponse> StartWithMenuAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        CallAsync(LifecycleTargets.Start, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.StartInstanceResponse, null, cancellationToken);

    public Task<InstanceMenu> MenuAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        CallAsync(LifecycleTargets.Menu, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.InstanceMenu, null, cancellationToken);

    public CreateInstanceRequest BareCreateRequest(Guid instanceId)
    {
        var request = CreateRequest(instanceId);
        return request with { Grant = request.Grant with { PluginTypeId = "pool-fixture-bare" } };
    }

    public Task<PluginHealthReport> HealthAsync(Guid instanceId, TimeSpan? deadline = null, CancellationToken cancellationToken = default) =>
        CallAsync(LifecycleTargets.Health, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.PluginHealthReport, deadline, cancellationToken);

    public Task<PoolEmpty> StopInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        CallEmptyAsync(LifecycleTargets.Stop, instanceId, cancellationToken);

    public Task<PoolEmpty> DisposeInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        CallEmptyAsync(LifecycleTargets.Dispose, instanceId, cancellationToken);

    public Task<PoolEmpty> ResyncAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ResyncForwardedAsync(instanceId, false, cancellationToken);

    public Task<PoolEmpty> CommandAsync(Guid instanceId, string source, string name, string payloadJson, CancellationToken cancellationToken = default) =>
        CallAsync(
            InputTargets.Command,
            new RawCommandRequest(instanceId, source, name, payloadJson, false),
            PoolPluginJson.Default.RawCommandRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken);

    public Task<PoolEmpty> TypedCommandAsync(Guid instanceId, string source, DeviceCommand command, CancellationToken cancellationToken = default) =>
        CallAsync(
            InputTargets.TypedCommand,
            new TypedCommandRequest(instanceId, source, command, false),
            PoolPluginJson.Default.TypedCommandRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken);

    public Task<PoolEmpty> ResyncForwardedAsync(Guid instanceId, bool forwarded, CancellationToken cancellationToken = default) =>
        CallAsync(
            InputTargets.Resync,
            new ResyncRequest(instanceId, forwarded),
            PoolPluginJson.Default.ResyncRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken);

    public Task<PoolEmpty> CommandForwardedAsync(Guid instanceId, string source, string name, string payloadJson, bool forwarded, CancellationToken cancellationToken = default) =>
        CallAsync(
            InputTargets.Command,
            new RawCommandRequest(instanceId, source, name, payloadJson, forwarded),
            PoolPluginJson.Default.RawCommandRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken);

    public Task<PoolEmpty> TypedCommandForwardedAsync(Guid instanceId, string source, DeviceCommand command, bool forwarded, CancellationToken cancellationToken = default) =>
        CallAsync(
            InputTargets.TypedCommand,
            new TypedCommandRequest(instanceId, source, command, forwarded),
            PoolPluginJson.Default.TypedCommandRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken);

    public Task<RedescribeAnswer> RedescribeAsync(Guid instanceId, string source, CancellationToken cancellationToken = default) =>
        CallAsync(
            InputTargets.Redescribe,
            new RedescribeRequest(instanceId, source, new RedescribeOptions()),
            PoolPluginJson.Default.RedescribeRequest,
            PoolPluginJson.Default.RedescribeAnswer,
            null,
            cancellationToken);

    public Task<PoolEmpty> NotifyAsync(Guid instanceId, string title, string message, CancellationToken cancellationToken = default) =>
        CallAsync(
            SinkTargets.Notify,
            new NotifyRequest(instanceId, title, message, null, null),
            PoolPluginJson.Default.NotifyRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken);

    public Task<TestNotifyResponse> TestNotifyAsync(Guid instanceId, string title, string message, CancellationToken cancellationToken = default) =>
        CallAsync(
            SinkTargets.TestNotify,
            new NotifyRequest(instanceId, title, message, null, null),
            PoolPluginJson.Default.NotifyRequest,
            PoolPluginJson.Default.TestNotifyResponse,
            null,
            cancellationToken);

    public static ScopeGrant ScopeGrantOf(string assemblySha256, string pluginTypeId = "pool-fixture", string? assemblyPath = null) =>
        new(pluginTypeId, assemblyPath ?? PoolFixtureAssemblies.PathOf("PluginForPool"), assemblySha256, ReplicaId, [], true, [], 0, [], null, 10_000, null);

    public Task<PoolEmpty> OpenScopeAsync(Guid bindingId, string assemblySha256 = "sha-1", string pluginTypeId = "pool-fixture", string? assemblyPath = null, Guid? subjectId = null, IReadOnlyList<string>? facades = null, string? filesDigest = null, CancellationToken cancellationToken = default) =>
        CallAsync(
            ScopeTargets.Open,
            new OpenScopeRequest(bindingId, subjectId ?? Guid.NewGuid(), Files.Prepared(ScopeGrantOf(assemblySha256, pluginTypeId, assemblyPath) with { Facades = facades ?? [], FilesDigest = filesDigest })),
            PoolPluginJson.Default.OpenScopeRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken);

    public Task<PoolEmpty> CloseScopeAsync(Guid bindingId) =>
        CallAsync(ScopeTargets.Close, new ScopeRef(bindingId), PoolPluginJson.Default.ScopeRef, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    public Task<PoolEmpty> CloseScopeAsync(Guid bindingId, TimeSpan deadline) =>
        CallAsync(ScopeTargets.Close, new ScopeRef(bindingId), PoolPluginJson.Default.ScopeRef, PoolProtocolJson.Default.PoolEmpty, deadline, CancellationToken.None);

    public Task<PoolEmpty> ReleaseTypeAsync(string pluginTypeId) =>
        CallAsync(ScopeTargets.Release, new TypeReleaseRequest(pluginTypeId), PoolPluginJson.Default.TypeReleaseRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    public async Task<(int Count, string ObjectId)> ProbeAsync(Guid? bindingId)
    {
        var answer = await Pair.A.CallAsync(
            TypeProbeEndpoints.Probe,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            TypeProbeJson.Default.ProbeAnswer,
            null,
            BindingMeta(bindingId),
            CancellationToken.None);
        var parts = answer.Text.Split(':');
        return (int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), parts[1]);
    }

    public Task<ProbeAnswer> RefusingAsync(Guid bindingId) =>
        Pair.A.CallAsync(TypeProbeEndpoints.Refusing, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None);

    public async Task<string> KnowsInstanceAsync(Guid bindingId, Guid instanceId) =>
        (await Pair.A.CallAsync(TypeProbeEndpoints.KnowsInstance, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None)).Text;

    public async Task<string> FactoryAsync(Guid bindingId) =>
        (await Pair.A.CallAsync(TypeProbeEndpoints.Factory, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None)).Text;

    public async Task<string> ParkingRegistrationAsync(Guid bindingId, CancellationToken cancellationToken = default) =>
        (await Pair.A.CallAsync(TypeProbeEndpoints.ParkingRegistration, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), cancellationToken)).Text;

    public async Task<string> FlakyRegistrationAsync(Guid bindingId) =>
        (await Pair.A.CallAsync(TypeProbeEndpoints.FlakyRegistration, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None)).Text;

    public Task<PoolEmpty> FaultAsync(Guid? bindingId) =>
        Pair.A.CallAsync(TypeProbeEndpoints.Fault, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, null, BindingMeta(bindingId), CancellationToken.None);

    public Task<PoolEmpty> OwnAsync(Guid bindingId, string name) =>
        Pair.A.CallAsync(TypeProbeEndpoints.Own, new ProbeAnswer(name), TypeProbeJson.Default.ProbeAnswer, PoolProtocolJson.Default.PoolEmpty, null, BindingMeta(bindingId), CancellationToken.None);

    public Task<ProbeAnswer> OwnLateAsync(Guid bindingId) =>
        Pair.A.CallAsync(TypeProbeEndpoints.OwnLate, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None);

    public async Task<string> TypesAsync(Guid bindingId) =>
        (await Pair.A.CallAsync(TypeProbeEndpoints.Types, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None)).Text;

    public Task<ProbeAnswer> ParkedTypesAsync(Guid bindingId) =>
        Pair.A.CallAsync(TypeProbeEndpoints.ParkedTypes, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None);

    public Task<ProbeAnswer> ParkedRegistrationAsync(Guid bindingId) =>
        Pair.A.CallAsync(TypeProbeEndpoints.ParkedRegistration, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, TypeProbeJson.Default.ProbeAnswer, null, BindingMeta(bindingId), CancellationToken.None);

    public Task<PoolEmpty> ParkAsync(Guid bindingId) =>
        Pair.A.CallAsync(TypeProbeEndpoints.Park, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, null, BindingMeta(bindingId), CancellationToken.None);

    private static Dictionary<string, string>? BindingMeta(Guid? bindingId) =>
        bindingId is { } id ? new Dictionary<string, string> { [PoolRequestMeta.Binding] = id.ToString("N") } : null;

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken) =>
        Pair.A.CallAsync(target, request, requestInfo, responseInfo, deadline, null, cancellationToken);

    public IReadOnlyList<T> Recorded<T>()
    {
        lock (gate)
        {
            return recorded.OfType<T>().ToList();
        }
    }

    public Task WaitForAsync<T>(int count) => WaitUntilAsync(() => recorded.OfType<T>().Count() >= count);

    public Task WaitForLogAsync(string message, int count = 1) =>
        WaitUntilAsync(() => recorded.OfType<LogBatch>().SelectMany(batch => batch.Entries).Count(entry => entry.Message == message) >= count);

    public IReadOnlyList<string> LogMessages() =>
        Recorded<LogBatch>().SelectMany(batch => batch.Entries).Select(entry => entry.Message).ToList();

    public IReadOnlyList<string?> Lanes
    {
        get
        {
            lock (gate)
            {
                return lanes.ToList();
            }
        }
    }

    public RevealAnswers AnswerReveals()
    {
        var answers = new RevealAnswers();
        Pair.A.Handle(BlockHostTargets.RevealSecret, PoolPluginJson.Default.BlockSecretRevealRequest, PoolPluginJson.Default.BlockSecretRevealResponse, (request, _, cancellationToken) => answers.AnswerAsync(request, cancellationToken));
        return answers;
    }

    public TriggerFireAnswers AnswerTriggerFires()
    {
        var answers = new TriggerFireAnswers();
        Pair.A.Handle(TriggerHostTargets.Fire, PoolPluginJson.Default.TriggerFireRequest, PoolProtocolJson.Default.PoolEmpty, (request, _, _) => answers.AnswerAsync(request));
        return answers;
    }

    public Hold HoldDeviceEvents() => heldDeviceEvents = new Hold();

    public TeardownClock SessionEnd() => new(PoolInstanceHost.ShutdownBudget, HostTime);

    public Hold HoldLogs() => heldLogs = new Hold();

    public async ValueTask DisposeAsync()
    {
        PoolFixtureGates.ReleaseAll(gates);
        var timers = HostTime.TimersCreated;
        var ending = Host.InstanceIds.Where(id => !hungInstances.Contains(id)).Select(Host.WhenCopyEnded).ToList();
        var stopping = Host.StopAllAsync(SessionEnd());
        using var guard = new CancellationTokenSource();
        var expired = Task.Delay(HangGuard, guard.Token);
        while (!stopping.IsCompleted)
        {
            var timerCreated = plugsHang ? HostTime.WhenTimersCreated(timers + 1) : NewSignal().Task;
            var finished = await Task.WhenAny(stopping, timerCreated, expired);
            if (finished == expired)
            {
                throw new TimeoutException($"The pool rig waited {HangGuard.TotalSeconds:0} s for the pool instance host to stop every instance and it had not.");
            }

            if (finished == timerCreated)
            {
                timers++;
                HostTime.Advance(TimeSpan.FromMinutes(1));
            }
        }

        await guard.CancelAsync();
        await stopping;
        await Types.CloseAllAsync(SessionEnd()).WaitAsync(HangGuard);
        await Task.WhenAll(ending).WaitAsync(HangGuard);
        Caller.Dispose();
        await Pair.DisposeAsync();
        await PluginFiles.DisposeAsync();
        filesRoot.Dispose();
        foreach (var probe in probes)
        {
            probe.Dispose();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task<PoolEmpty> CallEmptyAsync(string target, Guid instanceId, CancellationToken cancellationToken) =>
        CallAsync(target, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, null, cancellationToken);

    public async Task WaitUntilAsync(Func<bool> condition)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (condition())
            {
                return;
            }

            signal = NewSignal();
            waiting.Add((condition, signal));
        }

        await signal.Task.WaitAsync(HangGuard);
    }

    private void Record(object value)
    {
        lock (gate)
        {
            recorded.Add(value);
            foreach (var entry in waiting.Where(entry => entry.Condition()).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }
    }

    private void RegisterBackend()
    {
        Files.Register(Pair.A);
        Pair.A.Handle(BaselineTargets.Log, PoolPluginJson.Default.LogBatch, PoolProtocolJson.Default.PoolEmpty, async (request, _, _) =>
        {
            Record(request);
            if (Volatile.Read(ref heldLogs) is { } held)
            {
                await held.PassAsync();
            }

            return new PoolEmpty();
        });
        Pair.A.Handle(BaselineTargets.DeviceEvent, PoolPluginJson.Default.DeviceEventRequest, PoolProtocolJson.Default.PoolEmpty, async (request, context, _) =>
        {
            if (Volatile.Read(ref heldDeviceEvents) is { } held)
            {
                await held.PassAsync();
            }

            lock (gate)
            {
                lanes.Add(context.Meta.GetValueOrDefault(PoolRequestMeta.Lane));
            }

            Record(request);
            return new PoolEmpty();
        });
        RegisterRecording(BaselineTargets.Audit, PoolPluginJson.Default.AuditRequest);
        RegisterRecording(BaselineTargets.RaiseIssue, PoolPluginJson.Default.RaiseIssueRequest);
        RegisterRecording(BaselineTargets.ClearIssue, PoolPluginJson.Default.ClearIssueRequest);
        RegisterRecording(LeaseTargets.HolderTypedCommand, PoolLeaseJson.Default.HolderTypedCommandRequest);
        RegisterRecording(LeaseTargets.HolderCommand, PoolLeaseJson.Default.HolderRawCommandRequest);
        RegisterRecording(LeaseTargets.HolderResync, PoolLeaseJson.Default.HolderResyncRequest);
        Pair.A.Handle(BaselineTargets.Protect, PoolPluginJson.Default.ProtectRequest, PoolPluginJson.Default.ProtectResponse, (request, _, _) =>
        {
            Record(request);
            return Task.FromResult(new ProtectResponse(request.Data.AsEnumerable().Reverse().ToArray()));
        });
        Pair.A.Handle(BaselineTargets.Unprotect, PoolPluginJson.Default.ProtectRequest, PoolPluginJson.Default.ProtectResponse, (request, _, _) =>
        {
            Record(request);
            return Task.FromResult(new ProtectResponse(request.Data.AsEnumerable().Reverse().ToArray()));
        });
    }

    private void RegisterSignals() =>
        Pair.A.Handle(CameraHostTargets.Signal, PoolPluginJson.Default.CameraSignalRequest, PoolProtocolJson.Default.PoolEmpty, (request, _, _) =>
        {
            Record(request);
            return SignalRefusal(request) is { } code
                ? Task.FromException<PoolEmpty>(new PoolCallException(code, "The backend refused the signal."))
                : Task.FromResult(new PoolEmpty());
        });

    private void RegisterRecording<TRequest>(string target, JsonTypeInfo<TRequest> requestInfo)
        where TRequest : notnull =>
        Pair.A.Handle(target, requestInfo, PoolProtocolJson.Default.PoolEmpty, (request, _, _) =>
        {
            Record(request);
            return Task.FromResult(new PoolEmpty());
        });

    internal sealed class Hold
    {
        private readonly TaskCompletionSource entered = NewSignal();
        private readonly TaskCompletionSource release = NewSignal();

        public Task Entered => entered.Task;

        public void Release() => release.TrySetResult();

        public Task PassAsync()
        {
            entered.TrySetResult();
            return release.Task;
        }
    }
}

internal sealed class LoadedLocations : IDisposable
{
    private readonly ConcurrentBag<string> locations = [];

    public LoadedLocations() => AppDomain.CurrentDomain.AssemblyLoad += Record;

    public IReadOnlyCollection<string> Locations => locations;

    public void Dispose() => AppDomain.CurrentDomain.AssemblyLoad -= Record;

    private void Record(object? sender, AssemblyLoadEventArgs args) => locations.Add(args.LoadedAssembly.Location);
}
