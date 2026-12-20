#pragma warning disable RWMACHINE001
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices;
using Reeve.Application.Scenes;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Microsoft.Extensions.Http;
using Reeve.PluginAbstractions.Cameras;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Tests.Shared;

internal sealed class ReeveMachineEffects
{
    public IAutomationNotificationService Notifications { get; } = Substitute.For<IAutomationNotificationService>();

    public ISceneService Scenes { get; } = NewScenes();

    public IWorkflowService Workflows { get; } = Substitute.For<IWorkflowService>();

    public IDeviceService Devices { get; } = NewDevices();

    public ICameraMediaAccess CameraAccess { get; } = NewCameraAccess();

    public ICameraMediaOriginResolver CameraOrigins { get; } = NewCameraOrigins();

    public RecordingGate Gate { get; } = new();

    public ConcurrentQueue<string> HttpRequests { get; } = new();

    public RecordingStarter Starter { get; } = new();

    public int NotificationCount => Notifications.ReceivedCalls().Count();

    public int SceneCount => Scenes.ReceivedCalls().Count();

    public int CanonicalCommandCount => Devices.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IDeviceService.SendCanonicalCommandAsync));

    public int RawCommandCount => Devices.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IDeviceService.SetRawPropertiesAsync));

    public IReadOnlyList<IReadOnlyDictionary<string, System.Text.Json.JsonElement>> RawCommands => Devices.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == nameof(IDeviceService.SetRawPropertiesAsync))
        .Select(call => (IReadOnlyDictionary<string, System.Text.Json.JsonElement>)call.GetArguments()[2]!)
        .ToList();

    public IReadOnlyList<CameraNotificationMedia?> NotifiedMedia => Notifications.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == nameof(IAutomationNotificationService.SendNotificationAsync))
        .Select(call => (CameraNotificationMedia?)call.GetArguments()[4])
        .ToList();

    public IReadOnlyList<string> NotifiedMessages => Notifications.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == nameof(IAutomationNotificationService.SendNotificationAsync))
        .Select(call => (string)call.GetArguments()[2]!)
        .ToList();

    public string? BaseUrl { get; init; } = "https://home.test";

    private static IDeviceService NewDevices()
    {
        var devices = Substitute.For<IDeviceService>();
        var response = new DeviceCommandResponse(
            Guid.Parse("88888888-8888-8888-8888-888888888888"), Guid.Empty, "set", "Completed", null, ReeveMachineWorlds.T0, ReeveMachineWorlds.T0);
        devices.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Reeve.Contracts.Devices.Canonical.CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(response);
        devices.SetRawPropertiesAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, System.Text.Json.JsonElement>>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(response);
        return devices;
    }

    private static ICameraMediaAccess NewCameraAccess()
    {
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Guid.Parse("99999999-9999-9999-9999-999999999999"), "camera-1", DeviceType.Camera));
        return access;
    }

    private static ICameraMediaOriginResolver NewCameraOrigins()
    {
        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://wl:1984"), "/api/frame.jpeg", "/api/stream.mp4")
            {
                EventSnapshotPathTemplate = "/api/events/{eventId}/snapshot.jpg",
                EventClipPathTemplate = "/api/events/{eventId}/clip.mp4",
            });
        return origins;
    }

    private static ISceneService NewScenes()
    {
        var scenes = Substitute.For<ISceneService>();
        scenes.ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Contracts.SceneActivationResult(1, []));
        return scenes;
    }

    public sealed class RecordingGate : ILinkGate
    {
        private readonly ConcurrentQueue<MachineLinkGateRequest> asked = new();

        public IReadOnlyCollection<MachineLinkGateRequest> Asked => asked;

        public ValueTask<MachineLinkVerdict> DecideAsync(MachineLinkGateRequest request, CancellationToken cancellationToken)
        {
            asked.Enqueue(request);
            return ValueTask.FromResult(MachineLinkVerdict.Allowed);
        }
    }
}

internal sealed record ScriptStartRecord(Guid WorkflowId, Guid? ParentExecutionId, IReadOnlyList<Guid> Chain);

public enum ScriptStartAnswerKind
{
    Returns,
    Refuses,
    Parks,
}

internal sealed class RecordingStarter : IWorkflowEngine
{
    private readonly ConcurrentQueue<ScriptStartRecord> starts = new();

    public IReadOnlyCollection<ScriptStartRecord> Starts => starts;

    public ScriptStartAnswerKind Answer { get; set; } = ScriptStartAnswerKind.Returns;

    public IReadOnlyDictionary<string, object?> Outputs { get; set; } = new Dictionary<string, object?>();

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        Guid workflowId, WorkflowFire? fire, IReadOnlyDictionary<string, object?>? inputParameters, Guid? parentExecutionId = null,
        int? iterationIndex = null, string? callStackJson = null, CancellationToken cancellationToken = default)
    {
        starts.Enqueue(new ScriptStartRecord(workflowId, parentExecutionId, [.. ScriptHostServices.CurrentTriggerChain]));
        switch (Answer)
        {
            case ScriptStartAnswerKind.Refuses:
                WorkflowSubRunOutcomeScope.Current!.ReportRefused("the starter refused the run");
                break;
            case ScriptStartAnswerKind.Parks:
                WorkflowSubRunOutcomeScope.Current!.Report(parked: true, Guid.Parse("12121212-1212-1212-1212-121212121212"));
                break;
        }

        return Task.FromResult(Outputs);
    }

    public Task ResumeAsync(Guid executionId, Guid workflowId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<bool> IsBlockIdempotentAsync(Guid workflowId, string blockPath, Guid? versionId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

internal sealed record ReeveMachineCallee(Guid WorkflowId, Guid VersionId, ReeveWorkflow.Core.Model.WorkflowDefinition Graph);

internal sealed record ReeveMachineWorldOptions
{
    public MachineLeafMode Mode { get; init; } = MachineLeafMode.Pumped;

    public Guid Owner { get; init; } = ReeveMachineWorlds.Owner;

    public Func<TimeProvider, IReadOnlyList<WorkflowExpressionNamespace>>? Namespaces { get; init; }

    public IReadOnlyList<MachineDelivery>? Deliveries { get; init; }

    public IReadOnlyList<Guid>? StartChain { get; init; }

    public IReadOnlyList<ReeveMachineCallee> Callees { get; init; } = [];

    public IReadOnlyList<IWorkflowBlockFactory> ExtraBlocks { get; init; } = [];

    public Action<IServiceCollection, ReeveMachineEffects>? Configure { get; init; }

    public Func<TimeProvider, IHelperResolver>? Helpers { get; init; }

    public IReadOnlyDictionary<string, object?>? Parameters { get; init; }

    public CanvasSignature? Signature { get; init; }

    public Guid? TriggerId { get; init; }

    public TriggerEnvelope? Envelope { get; init; }

    public ReeveWorkflow.Core.Model.WorkflowRetryPolicy? RunRetryPolicy { get; init; }

    public Guid? UserId { get; init; }
}

internal static class ReeveMachineWorlds
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    public static readonly Guid ExecutionId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    public static readonly Guid Owner = Guid.Parse("55555555-5555-5555-5555-555555555555");

    public static MachineWorld Build(
        ReeveWorkflow.Core.Model.WorkflowDefinition graph, ReeveMachineEffects effects, ReeveMachineWorldOptions? options = null)
    {
        options ??= new();
        var clock = new FakeTimeProvider(T0);
        var ledger = new RecordingLedger();
        var shapes = new CatalogueBlockShapeSource(Registry(clock, ledger, options.ExtraBlocks));
        var compilation = CompilationOf(clock, options);
        var signature = options.Signature ?? CanvasSignature.Empty;
        var callees = options.Callees
            .Select(callee => MachineCompiledWorkflow.Compile(
                callee.Graph, shapes, CanvasSignature.Empty, compilation, workflowId: callee.WorkflowId, versionId: callee.VersionId) with { OwnerId = options.Owner })
            .ToList();
        var compiled = callees.Count == 0
            ? MachineCompiledWorkflow.Compile(graph, shapes, signature, compilation)
            : MachineCompiledWorkflow.CompileCalling(graph, shapes, signature, callees, compilation);
        return Assemble(compiled with { OwnerId = options.Owner }, clock, ledger, effects, options);
    }

    public static async Task<MachineCompiledWorkflow> CompileAsync(
        ReeveWorkflow.Core.Model.WorkflowDefinition graph, ReeveMachineWorldOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        var clock = new FakeTimeProvider(T0);
        var shapes = new CatalogueBlockShapeSource(Registry(clock, new RecordingLedger(), options.ExtraBlocks));
        var compilation = CompilationOf(clock, options);
        var signature = options.Signature ?? CanvasSignature.Empty;
        var callees = new List<MachineCompiledWorkflow>();
        foreach (var callee in options.Callees)
        {
            var compiledCallee = await MachineCompiledWorkflow.CompileAsync(
                callee.Graph, shapes, CanvasSignature.Empty, compilation, workflowId: callee.WorkflowId, versionId: callee.VersionId, cancellationToken: cancellationToken).ConfigureAwait(false);
            callees.Add(compiledCallee with { OwnerId = options.Owner });
        }

        var compiled = callees.Count == 0
            ? await MachineCompiledWorkflow.CompileAsync(graph, shapes, signature, compilation, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await MachineCompiledWorkflow.CompileCallingAsync(graph, shapes, signature, callees, compilation, cancellationToken: cancellationToken).ConfigureAwait(false);
        return compiled with { OwnerId = options.Owner };
    }

    public static MachineWorld Build(MachineCompiledWorkflow compiled, ReeveMachineEffects effects, ReeveMachineWorldOptions? options = null)
    {
        options ??= new();
        return Assemble(compiled, new FakeTimeProvider(T0), new RecordingLedger(), effects, options);
    }

    private static CompilationOptions CompilationOf(FakeTimeProvider clock, ReeveMachineWorldOptions options) => new()
    {
        TypeRegistry = TestTypeRegistry.Create(),
        NamespaceRegistrations = Namespaces(clock, options),
        HelperResolver = options.Helpers?.Invoke(clock) ?? NullHelperResolver.Instance,
    };

    private static IReadOnlyList<WorkflowExpressionNamespace> Namespaces(FakeTimeProvider clock, ReeveMachineWorldOptions options) =>
        [.. ReeveExpressionNamespaces.All, .. options.Namespaces?.Invoke(clock) ?? []];

    private static MachineWorld Assemble(
        MachineCompiledWorkflow compiled, FakeTimeProvider clock, RecordingLedger ledger, ReeveMachineEffects effects, ReeveMachineWorldOptions options)
    {
        MachineWorld? world = null;
        var start = new MachineRunStart(
            ExecutionId, options.UserId ?? options.Owner, options.Parameters ?? new Dictionary<string, object?>(), options.TriggerId, options.Envelope,
            options.StartChain ?? [], null, options.RunRetryPolicy);
        world = new MachineWorld(
            compiled,
            () => Registry(world!.Time, ledger, options.ExtraBlocks),
            clock,
            start,
            options: time => new WorkflowGraphExecutorOptions
            {
                TimeProvider = time,
                ExpressionNamespaces = Namespaces(clock, options),
                DurableSleepBlockTypeIds = ["WaitForDuration"],
            },
            helpers: () => options.Helpers?.Invoke(world!.Time) ?? NullHelperResolver.Instance,
            services: () => Services(clock, effects, options),
            ledger: ledger,
            sandbox: new ReeveWorkflowBlockSandbox(NullLoggerFactory.Instance),
            leafMode: options.Mode)
        {
            Gate = effects.Gate,
            RecheckInterval = TimeSpan.FromSeconds(new WorkflowOptions().WaitPollIntervalSeconds),
        };
        return options.Deliveries is null ? world : world = world.WithDeliveries(options.Deliveries);
    }

    public static IWorkflowBlocks BlocksFor(MachineWorld world, ReeveMachineWorldOptions options) =>
        Registry(world.Time, world.Ledger!, options.ExtraBlocks);

    private static WorkflowBlockRegistry Registry(TimeProvider time, RecordingLedger ledger, IReadOnlyList<IWorkflowBlockFactory> extra)
    {
        var standard = new ServiceCollection();
        standard.AddStandardWorkflowBlocks(blocks =>
        {
            blocks.Override<SsrfGuardedHttpRequestBlockFactory>("HttpRequest");
            blocks.Override<AuthorizingSubWorkflowBlockFactory>("SubWorkflow");
        });
        var factories = standard.BuildServiceProvider().GetServices<IWorkflowBlockFactory>();
        return new WorkflowBlockRegistry(
            [.. factories, new RecordingBlock(ledger, idempotent: true), .. extra], [new BuiltInWorkflowBlocks(time)], true);
    }

    private static ServiceProvider Services(FakeTimeProvider clock, ReeveMachineEffects effects, ReeveMachineWorldOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISystemClock>(new ClockOver(clock));
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(T0));
        services.AddSingleton(effects.Notifications);
        services.AddSingleton(effects.Scenes);
        services.AddSingleton(effects.Workflows);
        services.AddSingleton(effects.Devices);
        services.AddSingleton(effects.CameraAccess);
        services.AddSingleton(effects.CameraOrigins);
        services.AddSingleton<IOptions<ApplicationOptions>>(Options.Create(new ApplicationOptions { BaseUrl = effects.BaseUrl }));
        services.AddHttpClient("workflow-http-request").ConfigurePrimaryHttpMessageHandler(_ => new StubHandler(effects));
        services.AddSingleton<IWorkflowEngine>(effects.Starter);
        services.AddSingleton<IScriptHostServicesFactory>(provider => new ScriptHostServicesFactory(
            provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IHttpClientFactory>()));
        options.Configure?.Invoke(services, effects);
        return services.BuildServiceProvider();
    }

    private sealed class StubHandler(ReeveMachineEffects effects) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            effects.HttpRequests.Enqueue(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("stubbed") });
        }
    }

    private sealed class ClockOver(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
