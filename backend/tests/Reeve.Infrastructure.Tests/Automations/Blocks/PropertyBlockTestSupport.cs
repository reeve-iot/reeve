using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions.Devices;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Tests.Shared;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

internal static class PropertyBlockTestSupport
{
    public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-04T10:00:00Z");

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ReeveDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    public static void SeedDevice(
        ReeveDbContext db, Guid deviceId, CanonicalContracts.CanonicalDevice? state, CapabilityAvailabilityDescriptor? descriptor = null,
        string? deviceType = null)
    {
        var type = deviceType ?? state!.Type.ToString();
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{deviceId:N}", type, "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, type, $"Device {deviceId:N}", roomId: null, source, Now));
        db.SaveChanges();

        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id,
            JsonDocument.Parse("{\"garbage\":123}"),
            Now,
            Now,
            state is null ? null : JsonSerializer.SerializeToDocument(state, state.GetType(), SinkOptions),
            capabilityDescriptorJson: descriptor is null ? null : JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();
    }

    public static CapabilityAvailability Present(string key, CapabilityKind kind) => new(key, kind, true, key);

    public static CapabilityAvailabilityDescriptor Described(DeviceType type, params CapabilityAvailability[] capabilities) => new(type, capabilities);

    public static CapabilityAvailability Channels(string key, params int[] numbers) => new(key, CapabilityKind.Channel, true, "Channels")
    {
        Channels = [.. numbers.Select(n => new ChannelDeclaration(n, $"s{n}", $"Channel {n}"))],
    };

    public static Dictionary<string, object?> Target(Guid deviceId, string key) =>
        new() { ["Target"] = new PropertyRef(deviceId, key) };

    public static WorkflowBlockContext Context(
        ReeveDbContext db,
        IDeviceService? deviceService = null,
        IWorkflowBlockExpressions? expressions = null,
        IReadOnlyDictionary<string, ClosedPortType>? types = null,
        Guid[]? hiddenFromOwner = null,
        ISystemClock? clock = null,
        ILiveDeviceStates? liveStates = null)
    {
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(ReeveDbContext)).Returns(db);
        var views = IngestViews(db);
        services.GetService(typeof(DeviceIngestViewCache)).Returns(views);
        var authorization = OwnerAccess(hiddenFromOwner ?? []);
        services.GetService(typeof(IAuthorizationService)).Returns(authorization);
        var states = liveStates ?? new FakeLiveDeviceStates();
        services.GetService(typeof(ILiveDeviceStates)).Returns(states);
        if (deviceService is not null)
            services.GetService(typeof(IDeviceService)).Returns(deviceService);
        if (clock is not null)
            services.GetService(typeof(ISystemClock)).Returns(clock);

        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = Substitute.For<ILogger>(),
            Services = services,
            Types = types ?? new Dictionary<string, ClosedPortType>(),
        };
        return expressions is null ? context : new WorkflowBlockContext
        {
            ExecutionId = context.ExecutionId,
            UserId = context.UserId,
            Logger = context.Logger,
            Services = context.Services,
            Types = context.Types,
            Expressions = expressions,
        };
    }

    private static DeviceIngestViewCache IngestViews(ReeveDbContext db) =>
        new(
            (id, cancellationToken) => DeviceIngestView.LoadAsync(db, id, cancellationToken),
            new TestClock(Now),
            new FakeClusterBus(),
            new DeviceIngestViewPending(),
            new FakeDeviceView());

    public static IAuthorizationService OwnerAccess(params Guid[] hiddenFromOwner)
    {
        var hidden = hiddenFromOwner.ToHashSet();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var deviceId = call.ArgAt<Guid>(1);
                var visible = !hidden.Contains(deviceId);
                return new EffectiveDeviceAccessResponse(deviceId, visible, visible, "test", null);
            });
        authorization.GetAccessibleDevicesFilterAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => (System.Linq.Expressions.Expression<Func<LogicalDevice, bool>>)(d => !hidden.Contains(d.Id)));
        return authorization;
    }

    public static CompilationResult Compile(
        IWorkflowBlockFactory factory, string typeArgument, Guid deviceId, string key,
        IReadOnlyDictionary<string, object?>? literals = null, IReadOnlyDictionary<string, object?>? config = null)
    {
        var mappings = new Dictionary<string, object?>
        {
            ["Target"] = new { type = "literal", literalValue = new { deviceId = deviceId.ToString("D"), key } },
        };
        foreach (var (input, value) in literals ?? new Dictionary<string, object?>())
            mappings[input] = new { type = "literal", literalValue = value };

        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new WorkflowNodeDefinition
                {
                    Id = "n",
                    BlockTypeId = factory.BlockTypeId,
                    Config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(config ?? new Dictionary<string, object?>())),
                    TypeArguments = new Dictionary<string, string> { ["T"] = typeArgument },
                },
            ],
            Edges =
            [
                new WorkflowConnectionDefinition
                {
                    Id = "e", SourceNodeId = "start", TargetNodeId = "n", Mappings = JsonSerializer.SerializeToElement(mappings),
                },
            ],
        };

        return WorkflowCompiler.CompileAsync(definition, new OneBlock(factory), CanvasSignature.Empty,
            new CompilationOptions { TypeRegistry = TestTypeRegistry.Create() }).GetAwaiter().GetResult();
    }

    public static IReadOnlyDictionary<string, ClosedPortType> TypesOf(
        IWorkflowBlockFactory factory, string typeArgument, IReadOnlyDictionary<string, object?>? literals = null,
        IReadOnlyDictionary<string, object?>? config = null)
    {
        var result = Compile(factory, typeArgument, Guid.NewGuid(), "light.isOn", literals, config);
        result.Diagnostics.Should().BeEmpty();
        result.Fault.Should().BeNull();
        return result.Program!.Canvases.Single().Nodes.Single(n => n.NodeId == "n").Types;
    }

    private sealed class OneBlock(IWorkflowBlockFactory factory) : IBlockShapeSource
    {
        private readonly BlockShape shape = BlockShape.From(factory);

        public BlockShape? Find(string blockTypeId) =>
            string.Equals(blockTypeId, shape.BlockTypeId, StringComparison.OrdinalIgnoreCase) ? shape : null;
    }
}
