#pragma warning disable RWMACHINE001
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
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
using Reeve.PluginAbstractions.Cameras;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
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
        MachineWorld? world = null;
        var shapes = new CatalogueBlockShapeSource(Registry(clock, ledger, options.ExtraBlocks));
        var compilation = new CompilationOptions
        {
            TypeRegistry = TestTypeRegistry.Create(),
            NamespaceRegistrations = options.Namespaces?.Invoke(clock) ?? [],
        };
        var callees = options.Callees
            .Select(callee => MachineCompiledWorkflow.Compile(
                callee.Graph, shapes, CanvasSignature.Empty, compilation, workflowId: callee.WorkflowId, versionId: callee.VersionId) with { OwnerId = options.Owner })
            .ToList();
        var compiled = callees.Count == 0
            ? MachineCompiledWorkflow.Compile(graph, shapes, CanvasSignature.Empty, compilation)
            : MachineCompiledWorkflow.CompileCalling(graph, shapes, CanvasSignature.Empty, callees, compilation);
        compiled = compiled with { OwnerId = options.Owner };
        var start = new MachineRunStart(ExecutionId, options.Owner, new Dictionary<string, object?>(), null, null, options.StartChain ?? [], null, null);
        world = new MachineWorld(
            compiled,
            () => Registry(world!.Time, ledger, options.ExtraBlocks),
            clock,
            start,
            options: time => new WorkflowGraphExecutorOptions
            {
                TimeProvider = time,
                ExpressionNamespaces = options.Namespaces?.Invoke(clock) ?? [],
            },
            services: () => Services(clock, effects, options),
            ledger: ledger,
            leafMode: options.Mode)
        {
            Gate = effects.Gate,
        };
        return options.Deliveries is null ? world : world = world.WithDeliveries(options.Deliveries);
    }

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
        options.Configure?.Invoke(services, effects);
        return services.BuildServiceProvider();
    }

    private sealed class ClockOver(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
