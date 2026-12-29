using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WaitForPropertyEndToEndTests : IDisposable
{
    private const string Key = "light.brightness";

    private static readonly JsonSerializerOptions StateOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WaitForPropertyEndToEndTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => client.Dispose();

    [Fact]
    public async Task A_device_report_wakes_the_run_waiting_for_a_property()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await SeedLightAsync(brightness: 10);
        var workflowId = await CreateAsync(deviceId);
        var executed = await client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        executed.StatusCode.Should().Be(HttpStatusCode.OK, await executed.Content.ReadAsStringAsync());
        var parked = await MachineRunProbe.ParkedAsync(factory.Services, workflowId);

        await factory.Services.GetRequiredService<InfrastructureTypedDeviceStateFeed>().PublishAsync(
            new TypedDeviceSnapshot(deviceId, "ext", nameof(DeviceType.Light), true,
                new Dictionary<string, JsonElement>(), DateTimeOffset.UtcNow),
            new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal)
            {
                [Key] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 50),
            },
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(Guid.NewGuid(), 1, await WaitingRunsAsync(deviceId, parked.ExecutionId)),
            CancellationToken.None);

        (await MachineRunProbe.FinishedAsync(factory.Services, workflowId)).Outcome.Should().Be("Completed");
        (await MachineRunProbe.HistoryAsync(factory.Services, parked.ExecutionId)).OutputsJson
            .Should().Contain("satisfied");
    }

    private async Task<IReadOnlyList<WaitingRun>> WaitingRunsAsync(Guid deviceId, Guid executionId)
    {
        var states = factory.Services.GetRequiredService<ILiveDeviceStates>();
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var readings = await states.ReadAsync([new AskedDevice(deviceId, [])], bound.Token);
            if (readings[deviceId].WaitingRuns.Any(run => run.ExecutionId == executionId))
                return readings[deviceId].WaitingRuns;
            await Task.Delay(50, bound.Token);
        }
    }

    private async Task<Guid> CreateAsync(Guid deviceId)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in", blockTypeId = "WorkflowInput" },
                new
                {
                    id = "waiter",
                    blockTypeId = "WaitForProperty",
                    configuration = new { Predicate = "expr:${value} > 20", TimeoutSeconds = 120 },
                    typeArguments = new { T = "Number" },
                },
                new { id = "out", blockTypeId = "WorkflowOutput" },
            },
            edges = new object[]
            {
                new
                {
                    id = "c0", sourceNodeId = "in", targetNodeId = "waiter",
                    mappings = new { Target = new { type = "literal", literalValue = new { deviceId = deviceId.ToString("D"), key = Key } } },
                },
                new
                {
                    id = "c1", sourceNodeId = "waiter", targetNodeId = "out",
                    mappings = new { outcome = new { type = "direct", sourceOutputName = "Outcome" } },
                },
            },
        });
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("WaitForProperty E2E", null, SeededWorkflow.WellFormed(definition), null, """[{"name":"outcome","type":"String"}]"""));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    private async Task<Guid> SeedLightAsync(int brightness)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = DateTimeOffset.UtcNow;
        var deviceId = Guid.NewGuid();
        var instance = new PluginInstance(Guid.NewGuid(), "test-plugin", "Test Plugin", false, now);
        db.PluginInstances.Add(instance);
        var source = new DeviceSource(instance.Id, $"ext-{deviceId:N}", nameof(DeviceType.Light), "1.0", now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, nameof(DeviceType.Light), "Lamp", roomId: null, source, now));
        await db.SaveChangesAsync();

        var state = new LightDevice(deviceId, source.ExternalId, "Lamp", Online: true, LastUpdateUtc: now, IsOn: true, Brightness: brightness);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability(Key, CapabilityKind.Number, true, Key),
        ]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id,
            JsonDocument.Parse("{}"),
            now,
            now,
            JsonSerializer.SerializeToDocument(state, state.GetType(), StateOptions),
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        return deviceId;
    }
}
