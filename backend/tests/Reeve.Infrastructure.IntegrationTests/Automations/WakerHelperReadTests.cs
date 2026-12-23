using Reeve.Infrastructure.Workflows.Waking;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WakerHelperReadTests
{
    private const string Key = "light.brightness";

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class RecordingResolver(IHelperResolver inner) : IHelperResolver
    {
        private int _checks;
        private int _reads;

        public int Checks => Volatile.Read(ref _checks);

        public int Reads => Volatile.Read(ref _reads);

        public ConcurrentQueue<IReadOnlyCollection<HelperPath>> ReadPaths { get; } = new();

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _checks);
            return inner.CheckAsync(paths, cancellationToken);
        }

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            ReadPaths.Enqueue(paths.ToArray());
            return inner.ReadAsync(paths, cancellationToken);
        }
    }

    private sealed record Wired(
        ReeveDbContext Db, Workflow Workflow, Guid DeviceId, WorkflowEngine Engine, WorkflowSuspensionWaker Waker,
        InfrastructureTypedDeviceStateFeed Feed, List<WorkflowSuspensionWake> Wakes, RecordingResolver WakerResolver,
        RecordingResolver RunResolver, HelperQueryCounter Queries);

    private static async Task<Wired> WireAsync(string dbName)
    {
        var queries = new HelperQueryCounter();
        var db = TestDbContextFactory.Create(dbName);
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false, interceptors: [queries]));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>();
        services.AddScoped(_ => TestWorkflowEngine.NoCapabilities);
        services.AddScoped<IAuthorizationService>(provider =>
        {
            var scoped = provider.GetRequiredService<ReeveDbContext>();
            return new AuthorizationService(scoped, AccessViews.Over(scoped), HomeConfigs.Over(scoped), new TestClock(DateTimeOffset.UtcNow));
        });
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, now));
        db.SaveChanges();
        var deviceId = Guid.NewGuid();
        SeedLight(db, deviceId, brightness: 10, now);
        db.Helpers.Add(new Helper(Guid.NewGuid(), HelperType.Number, "limit", "limit", "5", "{}", null, userId, now));
        db.SaveChanges();
        var realResolver = new HelperResolver(scopeFactory, NullLogger<HelperResolver>.Instance);
        var wakerResolver = new RecordingResolver(realResolver);
        var runResolver = new RecordingResolver(realResolver);

        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new
                {
                    id = "waiter",
                    blockTypeId = "WaitForProperty",
                    configuration = new Dictionary<string, object?>
                    {
                        ["Predicate"] = "expr:${value} > ${helper.limit} + ${helper.limit}",
                        ["TimeoutSeconds"] = 600
                    },
                    typeArguments = new Dictionary<string, string> { ["T"] = "Number" }
                },
                new { id = "wf-out", blockTypeId = "WorkflowOutput" }
            },
            edges = new object[]
            {
                new
                {
                    id = "c1", sourceNodeId = "wf-in", targetNodeId = "waiter",
                    mappings = new Dictionary<string, object?>
                    {
                        ["Target"] = new { type = "literal", literalValue = new { deviceId = deviceId.ToString("D"), key = Key } }
                    }
                },
                new
                {
                    id = "c2", sourceNodeId = "waiter", targetNodeId = "wf-out",
                    mappings = new[]
                    {
                        new { sourceOutput = "Outcome", targetInput = "outcome" },
                        new { sourceOutput = "Value", targetInput = "value" }
                    }
                }
            }
        });

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WakerHelperRead", null, definition, null,
            """[{"name":"outcome","type":"String"},{"name":"value","type":"Number?"}]""", true, userId, now);
        await db.SeedWorkflowAsync(workflow);

        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions { ReplicaId = "replica-waker-helper-read" }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create());
        var registry = new WorkflowBlockRegistry([new WaitForPropertyBlockFactory(TimeProvider.System)], [], true);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            helperResolver: runResolver, runState: states, suspensionService: suspensions);
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            helperResolver: runResolver, runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);

        var store = new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore(scopeFactory, ReeveExpressionNamespaces.All);

        var wakeOptions = new WorkflowSuspensionWakeOptions
        {
            Kinds = [WorkflowSuspensionKind.Predicate],
            PollInterval = TimeSpan.FromMinutes(5),
            ExpressionNamespaces = [ReeveExpressionNamespaces.Trigger],
            NamespaceScopeFactory = scopeFactory,
        };
        var waker = new WorkflowSuspensionWaker(
            store, resumer, NullLogger.Instance, TestWorkflowEngine.Compiler(scopeFactory, registry, wakerResolver), wakeOptions, helperResolver: wakerResolver,
            scopes: new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory(scopeFactory));

        var source = new ReeveWorkflowWakeSource(store, NullLogger<ReeveWorkflowWakeSource>.Instance);
        var wakes = new List<WorkflowSuspensionWake>();
        source.Subscribe((wake, _) =>
        {
            lock (wakes) wakes.Add(wake);
            return Task.CompletedTask;
        });
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        await new WorkflowRunPropertyWakeFeed(feed, new OneXRunWaker(source), Reeve.Tests.Shared.TestMatchGate.EveryDeviceVisible, NullLogger<WorkflowRunPropertyWakeFeed>.Instance)
            .StartAsync(CancellationToken.None);

        return new Wired(db, workflow, deviceId, engine, waker, feed, wakes, wakerResolver, runResolver, queries);
    }

    private static void SeedLight(ReeveDbContext db, Guid deviceId, int brightness, DateTimeOffset now)
    {
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", nameof(DeviceType.Light), "1.0", now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, nameof(DeviceType.Light), "Lamp", roomId: null, source, now));
        db.SaveChanges();

        var state = new LightDevice(deviceId, source.ExternalId, "Lamp", Online: true, LastUpdateUtc: now, IsOn: true, Brightness: brightness);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "light.isOn"),
            new CapabilityAvailability(Key, CapabilityKind.Number, true, Key),
        ]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id,
            JsonDocument.Parse("{}"),
            now,
            now,
            JsonSerializer.SerializeToDocument(state, state.GetType(), SinkOptions),
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();
    }

    private static Task ReportAsync(Wired wired, string key, CanonicalCapabilityStateValue? value) =>
        wired.Feed.PublishAsync(
            new TypedDeviceSnapshot(wired.DeviceId, "ext", nameof(DeviceType.Light), true,
                new Dictionary<string, JsonElement>(), DateTimeOffset.UtcNow),
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal) { [key] = value },
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(Guid.NewGuid(), 1),
            CancellationToken.None);

    private static async Task<List<WorkflowSuspension>> SuspensionsAsync(Wired wired)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .Where(row => row.WorkflowId == wired.Workflow.Id).ToListAsync();
    }

    [Fact]
    public async Task A_template_reading_a_helper_twice_reads_it_once_per_candidate_and_runs_no_blocking_helper_query()
    {
        var wired = await WireAsync(nameof(A_template_reading_a_helper_twice_reads_it_once_per_candidate_and_runs_no_blocking_helper_query));
        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        (await SuspensionsAsync(wired)).Should().ContainSingle().Which.Status.Should().Be(WorkflowSuspensionStatus.Suspended,
            "brightness 10 does not exceed 5 + 5");

        await ReportAsync(wired, Key, new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 50));
        var wake = wired.Wakes.Should().ContainSingle().Subject;

        int calls() => wired.WakerResolver.Checks + wired.WakerResolver.Reads + wired.RunResolver.Checks + wired.RunResolver.Reads;
        var callsBefore = calls();
        var wakerReadsBefore = wired.WakerResolver.Reads;
        var queriesBefore = wired.Queries.Total;
        var moved = false;
        var givenUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (!moved && DateTimeOffset.UtcNow < givenUpAt)
        {
            var readsAtCall = wired.WakerResolver.Reads;
            moved = await wired.Waker.WakeNowAsync(wake, CancellationToken.None);
            (wired.WakerResolver.Reads - readsAtCall).Should().BeLessThanOrEqualTo(1, "one candidate is one snapshot, whatever the template reads");
            if (!moved)
                await Task.Delay(250);
        }

        moved.Should().BeTrue("50 exceeds 5 + 5");
        wired.WakerResolver.Reads.Should().BeGreaterThan(wakerReadsBefore, "the template reads a helper, so the candidate was read for it");
        wired.WakerResolver.ReadPaths.Should().NotBeEmpty().And.OnlyContain(paths => paths.Count == 1, "${helper.limit} is asked for once however often the template spells it");
        wired.RunResolver.ReadPaths.Should().NotBeEmpty().And.OnlyContain(paths => paths.Count == 1, "the resumed node reads the helper once as well");
        wired.Queries.Synchronous.Should().Be(0, "no helper lookup blocks a thread");
        (wired.Queries.Total - queriesBefore).Should().Be(calls() - callsBefore, "the resolver answers each call it is given with one query");
        (await SuspensionsAsync(wired)).Single().Status.Should().Be(WorkflowSuspensionStatus.Resumed);
    }
}
