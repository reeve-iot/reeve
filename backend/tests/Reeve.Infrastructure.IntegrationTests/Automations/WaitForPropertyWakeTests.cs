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
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WaitForPropertyWakeTests
{
    private const string Key = "light.brightness";

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Wired(
        ReeveDbContext Db, Workflow Workflow, Guid DeviceId, WorkflowEngine Engine, WorkflowSuspensionWaker Waker,
        InfrastructureTypedDeviceStateFeed Feed, List<WorkflowSuspensionWake> Wakes);

    private static async Task<Wired> WireAsync(string dbName)
    {
        var db = TestDbContextFactory.Create(dbName);
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>();
        services.AddScoped(_ => Substitute.For<IWorkflowAuthorization>());
        services.AddScoped<IAuthorizationService>(provider =>
        {
            var scoped = provider.GetRequiredService<ReeveDbContext>();
            return new AuthorizationService(scoped, HomeConfigs.Over(scoped), new TestClock(DateTimeOffset.UtcNow));
        });
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, now));
        db.SaveChanges();
        var deviceId = Guid.NewGuid();
        SeedLight(db, deviceId, brightness: 10, now);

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
                        ["Predicate"] = "expr:${value} > 20",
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

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WaitForPropertyWake", null, definition, null,
            """[{"name":"outcome","type":"String"},{"name":"value","type":"Number?"}]""", true, userId, now);
        await db.SeedWorkflowAsync(workflow);

        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions { ReplicaId = "replica-property-wake" }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry([new WaitForPropertyBlockFactory()], []);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions);
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);

        var store = new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore(scopeFactory, ReeveExpressionNamespaces.All);

        var wakeOptions = new WorkflowSuspensionWakeOptions
        {
            Kinds = [WorkflowSuspensionKind.Predicate],
            PollInterval = TimeSpan.FromMinutes(5),
            ExpressionNamespaces = [ReeveExpressionNamespaces.Trigger],
            NamespaceScopeFactory = scopeFactory,
        };
        var waker = new WorkflowSuspensionWaker(
            store, resumer, NullLogger.Instance, TestWorkflowEngine.Compiler(scopeFactory, registry), wakeOptions, helperResolver: null,
            scopes: new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory(scopeFactory));

        var source = new ReeveWorkflowWakeSource(store, NullLogger<ReeveWorkflowWakeSource>.Instance);
        var wakes = new List<WorkflowSuspensionWake>();
        source.Subscribe((wake, _) =>
        {
            lock (wakes) wakes.Add(wake);
            return Task.CompletedTask;
        });
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        await new ReeveWorkflowPredicateWakeFeed(feed, source, Reeve.Tests.Shared.TestTriggerSync.EveryDeviceVisible, NullLogger<ReeveWorkflowPredicateWakeFeed>.Instance)
            .StartAsync(CancellationToken.None);

        return new Wired(db, workflow, deviceId, engine, waker, feed, wakes);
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
    public async Task A_canonical_report_on_the_typed_feed_resumes_the_parked_run_satisfied_with_the_reported_value()
    {
        var wired = await WireAsync(nameof(A_canonical_report_on_the_typed_feed_resumes_the_parked_run_satisfied_with_the_reported_value));

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        var parked = (await SuspensionsAsync(wired)).Should().ContainSingle().Subject;
        parked.Status.Should().Be(WorkflowSuspensionStatus.Suspended, "brightness 10 does not satisfy ${value} > 20");
        parked.Kind.Should().Be(WorkflowSuspensionKind.Predicate);

        await ReportAsync(wired, "light.isOn", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false));
        wired.Wakes.Should().BeEmpty("a report of another key of the device holds no value for the row's key");

        await ReportAsync(wired, Key, new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 50));
        var wake = wired.Wakes.Should().ContainSingle().Subject;
        wake.SuspensionId.Should().Be(parked.Id);
        wake.Reason.Should().Be(WorkflowSuspensionWakeReasons.Poll);
        wake.Variables.Should().ContainKey("value").WhoseValue.Should().Be(50d);

        var moved = false;
        var givenUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (!moved && DateTimeOffset.UtcNow < givenUpAt)
        {
            moved = await wired.Waker.WakeNowAsync(wake, CancellationToken.None);
            if (!moved)
                await Task.Delay(250);
        }

        moved.Should().BeTrue("50 satisfies the predicate");
        var resumed = (await SuspensionsAsync(wired)).Single();
        resumed.Status.Should().Be(WorkflowSuspensionStatus.Resumed);
        using (var outcome = JsonDocument.Parse(resumed.OutcomeJson!))
        {
            outcome.RootElement.GetProperty("outcome").GetString().Should().Be("satisfied");
            outcome.RootElement.GetProperty("value").GetDouble().Should().Be(50);
        }

        var log = await wired.Db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .SingleAsync(entry => entry.WorkflowId == wired.Workflow.Id);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded, log.ErrorMessage);
        log.OutputsJson.Should().NotBeNull("the run ends at its WorkflowOutput node");
        using var outputs = JsonDocument.Parse(log.OutputsJson!);
        outputs.RootElement.GetProperty("outcome").GetString().Should().Be("satisfied",
            "the resumed node answers Outcome satisfied");
        var value = outputs.RootElement.GetProperty("value");
        value.ValueKind.Should().Be(JsonValueKind.Number, "Value is the Number the predicate held for");
        value.GetDouble().Should().Be(50);
    }
}
