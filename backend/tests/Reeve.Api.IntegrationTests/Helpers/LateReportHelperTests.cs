using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Api.IntegrationTests.Automations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.Helpers;

[Collection("IntegrationTests")]
public sealed class LateReportHelperTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private const string ExternalId = "ext-kitchen";
    private const double Warm = 25;
    private const double Cold = 15;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions StateOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient client = factory.CreateClient();

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        factory.Clock.Reset();
    }

    public ValueTask DisposeAsync()
    {
        factory.Clock.Reset();
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_late_report_updates_the_helpers_computed_from_it_and_starts_no_automation()
    {
        var (deviceId, instanceId) = await SeedSensorAsync();
        var isWarm = await CreateHelperAsync("is_warm", "${device.kitchen.sensor.temperature} > 22");
        await HelperAsync(isWarm, "true");
        var isCold = await CreateHelperAsync("is_cold", "!${helper.is_warm}");
        await HelperAsync(isCold, "false");
        var afterLate = new[] { await CreateAutomationAsync(isWarm, "false"), await CreateAutomationAsync(isCold, "true") };
        var afterFresh = new[] { await CreateAutomationAsync(isWarm, "true"), await CreateAutomationAsync(isCold, "false") };
        await factory.AwaitAppliedAsync();
        await using var sink = CreateSink(instanceId);
        factory.Clock.UtcNow += TimeSpan.FromMinutes(10);

        await ReportAsync(sink, deviceId, Cold, age: TimeSpan.FromMinutes(5));
        await HelperAsync(isWarm, "false");
        await HelperAsync(isCold, "true");

        await ReportAsync(sink, deviceId, Warm, age: TimeSpan.Zero);
        foreach (var workflowId in afterFresh)
        {
            await MachineRunProbe.FinishedAsync(factory.Services, workflowId);
        }

        foreach (var workflowId in afterLate)
        {
            (await MachineRunProbe.RunsOfAsync(factory.Services, workflowId)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task A_fresh_report_that_follows_late_ones_at_once_starts_its_automation()
    {
        var (deviceId, instanceId) = await SeedSensorAsync();
        var isCold = await CreateHelperAsync("is_cold", "${device.kitchen.sensor.temperature} < 22");
        var isColdIndoors = await CreateHelperAsync("is_cold_indoors", "${helper.is_cold}");
        await HelperAsync(isColdIndoors, "false");
        var afterFresh = new[] { await CreateAutomationAsync(isCold, "true"), await CreateAutomationAsync(isColdIndoors, "true") };
        await factory.AwaitAppliedAsync();
        await using var sink = CreateSink(instanceId);
        factory.Clock.UtcNow += TimeSpan.FromMinutes(10);

        for (var minutes = 9; minutes > 2; minutes--)
        {
            await ReportAsync(sink, deviceId, Warm + minutes, age: TimeSpan.FromMinutes(minutes));
        }

        await ReportAsync(sink, deviceId, Cold, age: TimeSpan.Zero);

        foreach (var workflowId in afterFresh)
        {
            await MachineRunProbe.FinishedAsync(factory.Services, workflowId);
        }
    }

    private Task ReportAsync(InfrastructureDeviceEventSink sink, Guid deviceId, double temperature, TimeSpan age)
    {
        factory.Clock.UtcNow += TimeSpan.FromSeconds(1);
        return sink.DeviceStateChangedAsync(ExternalId, Sensor(deviceId, temperature, factory.Clock.UtcNow - age), null, CancellationToken.None);
    }

    private static SensorDevice Sensor(Guid deviceId, double temperature, DateTimeOffset observedAtUtc) =>
        new(deviceId, ExternalId, "kitchen", Online: true, LastUpdateUtc: observedAtUtc, Temperature: temperature);

    private async Task HelperAsync(Guid helperId, string value)
    {
        using var bound = new CancellationTokenSource(HangGuard);
        HelperDto? last = null;
        while (last is not { LastEvaluationStatus: nameof(HelperEvaluationStatus.Ok) } || last.ValueJson.Trim() != value)
        {
            if (bound.IsCancellationRequested)
                throw new TimeoutException($"The helper never became {value}. It is {last?.ValueJson}, {last?.LastEvaluationStatus}.");
            await Task.Delay(50);
            last = await client.GetFromJsonAsync<HelperDto>($"api/helpers/{helperId}");
        }
    }

    private async Task<Guid> CreateHelperAsync(string name, string expression)
    {
        var response = await client.PostAsJsonAsync("api/helpers", new CreateHelperRequest(
            "ExpressionDerived", name, name, "false", "{}", null,
            ExpressionBody: expression, EvaluationDebounceMs: 0, ResultType: "Boolean"));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<HelperDto>())!.Id;
    }

    private async Task<Guid> CreateAutomationAsync(Guid helperId, string toValue)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in", blockTypeId = "WorkflowInput" },
                new { id = "sum", blockTypeId = "Expression", configuration = new { Expression = "expr:1 + 1" } },
            },
            edges = new object[] { new { id = "e0", sourceNodeId = "in", targetNodeId = "sum", mappings = new { } } },
        });
        var workflow = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
            $"Runs when {helperId:N} becomes {toValue}", null, SeededWorkflow.WellFormed(definition), null, null));
        workflow.IsSuccessStatusCode.Should().BeTrue(await workflow.Content.ReadAsStringAsync());
        var workflowId = (await workflow.Content.ReadCreatedWorkflowAsync())!.Id;
        var automation = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            $"On {toValue} of {helperId:N}", null, workflowId, null,
            [new CreateAutomationTriggerRequest("StateChange", $$"""{"helperId":"{{helperId}}","toValue":"{{toValue}}"}""")]));
        automation.IsSuccessStatusCode.Should().BeTrue(await automation.Content.ReadAsStringAsync());
        return workflowId;
    }

    private async Task<(Guid DeviceId, Guid InstanceId)> SeedSensorAsync()
    {
        var instanceId = await factory.CreatePluginInstanceAsync("virtual-devices", "Kitchen");
        var deviceId = await factory.CreateLogicalDeviceAsync("Sensor", "kitchen", null, instanceId, ExternalId);
        var now = factory.Clock.UtcNow;
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Sensor, [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, false, "Temperature")]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var sourceId = database.LogicalDevices.Where(device => device.Id == deviceId)
                .SelectMany(device => device.Sources).Select(source => source.Id).Single();
            database.DeviceCurrentStates.Add(new DeviceCurrentState(
                sourceId, JsonDocument.Parse("{}"), now, now,
                JsonSerializer.SerializeToDocument(Sensor(deviceId, Warm, now), StateOptions),
                JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
            await database.SaveChangesAsync();
        }

        await factory.WaitForDeviceNameAsync(deviceId, "kitchen");
        return (deviceId, instanceId);
    }

    private InfrastructureDeviceEventSink CreateSink(Guid instanceId)
    {
        var services = factory.Services;
        return new InfrastructureDeviceEventSink(
            instanceId,
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<DeviceIngestViewCache>(),
            services.GetRequiredService<InfrastructureDeviceStateFeed>(),
            services.GetRequiredService<InfrastructureTypedDeviceStateFeed>(),
            services.GetRequiredService<InfrastructureDeviceEventFeed>(),
            factory.Clock,
            services.GetRequiredService<ILogger<InfrastructureDeviceEventSink>>(),
            "virtual-devices");
    }
}
