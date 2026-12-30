using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Api.IntegrationTests.Automations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ContractFailoverPolicy = Reeve.Contracts.Devices.FailoverPolicy;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Api.IntegrationTests.Devices;

[Collection("IntegrationTests")]
public sealed class ActiveSourceSwitchTests : IAsyncLifetime
{
    private const string Key = "light.brightness";
    private const string PluginTypeId = "test-plugin";
    private const int Dim = 10;
    private const int Bright = 50;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions StateOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public ActiveSourceSwitchTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            "source-switch-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        factory.Clock.Reset();
    }

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    public enum Cause
    {
        PluginReportsTheSourceOffline,
        PluginRemovesTheSource,
        PluginInstanceIsDeleted,
        HostRecordsAnOutage,
        HostLiftsAnOutage,
        OperatorPromotes,
        OperatorReorders,
        OperatorLeavesSticky,
        OperatorDetaches,
        OperatorRemovesTheSource,
        OperatorMerges,
    }

    [Theory]
    [InlineData(Cause.PluginReportsTheSourceOffline)]
    [InlineData(Cause.PluginRemovesTheSource)]
    [InlineData(Cause.PluginInstanceIsDeleted)]
    [InlineData(Cause.HostRecordsAnOutage)]
    [InlineData(Cause.HostLiftsAnOutage)]
    [InlineData(Cause.OperatorPromotes)]
    [InlineData(Cause.OperatorReorders)]
    [InlineData(Cause.OperatorLeavesSticky)]
    [InlineData(Cause.OperatorDetaches)]
    [InlineData(Cause.OperatorRemovesTheSource)]
    [InlineData(Cause.OperatorMerges)]
    public async Task A_switch_reaches_the_helper_and_the_waiting_run_and_starts_no_automation(Cause cause)
    {
        var lamp = await SeedAsync(cause);
        var helperId = await CreateHelperAsync();
        await HelperAsync(helperId, "false");
        var workflowId = await CreateWorkflowAsync(lamp.DeviceId);
        var executed = await client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        executed.StatusCode.Should().Be(HttpStatusCode.OK, await executed.Content.ReadAsStringAsync());
        var parked = await MachineRunProbe.ParkedAsync(factory.Services, workflowId);
        await AttachedAsync(lamp.DeviceId, parked.ExecutionId);
        var writes = RecordWrites(lamp.DeviceId);

        await SwitchAsync(cause, lamp);

        await HelperAsync(helperId, "true");
        (await MachineRunProbe.FinishedAsync(factory.Services, workflowId)).Outcome.Should().Be("Completed");
        (await MachineRunProbe.HistoryAsync(factory.Services, parked.ExecutionId)).OutputsJson.Should().Contain("satisfied");
        writes.Should().BeEmpty("a switch of the source is no change of a value, so no trigger may see it");
    }

    [Fact]
    public async Task A_sticky_device_stays_on_the_backup_after_the_main_source_returns_and_leaves_it_when_it_fails()
    {
        var lamp = await SeedLampAsync(Dim, Bright, FailoverPolicy.Sticky);
        await using var main = CreateSink(lamp.MainInstanceId);
        await using var backup = CreateSink(lamp.BackupInstanceId);
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.MainSourceId);

        await main.DeviceAvailabilityChangedAsync(lamp.MainExternalId, false, CancellationToken.None);
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.BackupSourceId);

        await main.DeviceAvailabilityChangedAsync(lamp.MainExternalId, true, CancellationToken.None);
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.BackupSourceId, "sticky keeps the source that took over");

        await backup.DeviceAvailabilityChangedAsync(lamp.BackupExternalId, false, CancellationToken.None);
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.MainSourceId);

        await backup.DeviceAvailabilityChangedAsync(lamp.BackupExternalId, true, CancellationToken.None);
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.MainSourceId);
    }

    [Fact]
    public async Task A_sticky_device_stays_on_the_backup_after_the_plugin_of_the_main_source_runs_again()
    {
        var lamp = await SeedLampAsync(Dim, Bright, FailoverPolicy.Sticky);

        await OutageAsync(outage => outage.RecordAsync(lamp.MainInstanceId, CancellationToken.None));
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.BackupSourceId);

        await OutageAsync(outage => outage.LiftAsync(lamp.MainInstanceId, CancellationToken.None));
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.BackupSourceId);

        await OutageAsync(outage => outage.RecordAsync(lamp.BackupInstanceId, CancellationToken.None));
        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.MainSourceId);
    }

    [Fact]
    public async Task Asking_for_the_active_source_writes_nothing()
    {
        var lamp = await SeedLampAsync(Dim, Bright, FailoverPolicy.PreferPrimary);
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await database.LogicalDevices.Where(device => device.Id == lamp.DeviceId)
            .ExecuteUpdateAsync(set => set.SetProperty(device => device.LastActiveSourceId, (Guid?)null));

        (await ActiveSourceAsync(lamp.DeviceId)).Should().Be(lamp.MainSourceId);

        (await database.LogicalDevices.AsNoTracking().SingleAsync(device => device.Id == lamp.DeviceId))
            .LastActiveSourceId.Should().BeNull();
    }

    private Task<Lamp> SeedAsync(Cause cause) => cause switch
    {
        Cause.HostLiftsAnOutage => SeedInOutageAsync(),
        Cause.OperatorLeavesSticky => SeedStuckOnTheBackupAsync(),
        _ => SeedLampAsync(Dim, Bright, FailoverPolicy.PreferPrimary),
    };

    private async Task<Lamp> SeedInOutageAsync()
    {
        var lamp = await SeedLampAsync(Bright, Dim, FailoverPolicy.PreferPrimary);
        await OutageAsync(outage => outage.RecordAsync(lamp.MainInstanceId, CancellationToken.None));
        return lamp;
    }

    private async Task<Lamp> SeedStuckOnTheBackupAsync()
    {
        var lamp = await SeedLampAsync(Bright, Dim, FailoverPolicy.Sticky);
        await using var main = CreateSink(lamp.MainInstanceId);
        await main.DeviceAvailabilityChangedAsync(lamp.MainExternalId, false, CancellationToken.None);
        await main.DeviceAvailabilityChangedAsync(lamp.MainExternalId, true, CancellationToken.None);
        return lamp;
    }

    private async Task SwitchAsync(Cause cause, Lamp lamp)
    {
        switch (cause)
        {
            case Cause.PluginReportsTheSourceOffline:
                await using (var sink = CreateSink(lamp.MainInstanceId))
                    await sink.DeviceAvailabilityChangedAsync(lamp.MainExternalId, false, CancellationToken.None);
                break;
            case Cause.PluginRemovesTheSource:
                await using (var sink = CreateSink(lamp.MainInstanceId))
                    await sink.DeviceRemovedAsync(lamp.MainExternalId, CancellationToken.None);
                break;
            case Cause.PluginInstanceIsDeleted:
                await SucceedAsync(client.DeleteAsync($"api/plugins/instances/{lamp.MainInstanceId}"));
                break;
            case Cause.HostRecordsAnOutage:
                await OutageAsync(outage => outage.RecordAsync(lamp.MainInstanceId, CancellationToken.None));
                break;
            case Cause.HostLiftsAnOutage:
                await OutageAsync(outage => outage.LiftAsync(lamp.MainInstanceId, CancellationToken.None));
                break;
            case Cause.OperatorPromotes:
                await SucceedAsync(client.PostAsync($"api/logical-devices/{lamp.DeviceId}/sources/{lamp.BackupSourceId}/promote", null));
                break;
            case Cause.OperatorReorders:
                await SucceedAsync(client.PutAsJsonAsync(
                    $"api/logical-devices/{lamp.DeviceId}/source-priorities",
                    new ReorderPrioritiesRequest([lamp.BackupSourceId, lamp.MainSourceId])));
                break;
            case Cause.OperatorLeavesSticky:
                await SucceedAsync(client.PutAsJsonAsync(
                    $"api/logical-devices/{lamp.DeviceId}/failover-policy",
                    new SetFailoverPolicyRequest(ContractFailoverPolicy.PreferPrimary)));
                break;
            case Cause.OperatorDetaches:
                await SucceedAsync(client.PostAsync($"api/logical-devices/{lamp.DeviceId}/sources/{lamp.MainSourceId}/detach", null));
                break;
            case Cause.OperatorRemovesTheSource:
                await SucceedAsync(client.DeleteAsync($"api/devices/sources/{lamp.MainSourceId}"));
                break;
            case Cause.OperatorMerges:
                await MergeIntoAnUnreachableDeviceAsync(lamp);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(cause), cause, null);
        }
    }

    private async Task MergeIntoAnUnreachableDeviceAsync(Lamp lamp)
    {
        await SucceedAsync(client.PostAsync($"api/logical-devices/{lamp.DeviceId}/sources/{lamp.BackupSourceId}/detach", null));
        await using (var sink = CreateSink(lamp.MainInstanceId))
            await sink.DeviceAvailabilityChangedAsync(lamp.MainExternalId, false, CancellationToken.None);
        await using var scope = factory.Services.CreateAsyncScope();
        var other = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().LogicalDevices.AsNoTracking()
            .Where(device => device.Sources.Any(source => source.Id == lamp.BackupSourceId)).Select(device => device.Id).SingleAsync();
        await SucceedAsync(client.PostAsync($"api/logical-devices/{lamp.DeviceId}/merge/{other}", null));
    }

    private static async Task SucceedAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.IsSuccessStatusCode.Should().BeTrue(
            "the request answered {0}: {1}", response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private ConcurrentQueue<string> RecordWrites(Guid deviceId)
    {
        var writes = new ConcurrentQueue<string>();
        factory.Services.GetRequiredService<InfrastructureDeviceStateFeed>().Subscribe((snapshot, _) =>
        {
            if (snapshot.LogicalDeviceId == deviceId)
                writes.Enqueue(snapshot.SourceId);
            return Task.CompletedTask;
        });
        return writes;
    }

    private async Task OutageAsync(Func<IPluginInstanceOutage, Task> act)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<IPluginInstanceOutage>());
    }

    private async Task<Guid?> ActiveSourceAsync(Guid deviceId) =>
        await client.GetFromJsonAsync<Guid?>($"api/logical-devices/{deviceId}/active-source");

    private async Task AttachedAsync(Guid deviceId, Guid executionId)
    {
        var states = factory.Services.GetRequiredService<ILiveDeviceStates>();
        using var bound = new CancellationTokenSource(HangGuard);
        while (!(await states.ReadAsync([new AskedDevice(deviceId, [])], bound.Token))[deviceId]
                   .WaitingRuns.Any(run => run.ExecutionId == executionId))
        {
            await Task.Delay(50, bound.Token);
        }
    }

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

    private async Task<Guid> CreateHelperAsync()
    {
        var response = await client.PostAsJsonAsync("api/helpers", new CreateHelperRequest(
            "ExpressionDerived", "lamp_is_bright", "Lamp is bright", "false", "{}", null,
            ExpressionBody: "${device.lamp.light.brightness} > 20", EvaluationDebounceMs: 0, ResultType: "Boolean"));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<HelperDto>())!.Id;
    }

    private async Task<Guid> CreateWorkflowAsync(Guid deviceId)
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
                    configuration = new { Predicate = "expr:${value} > 20", TimeoutSeconds = 3600 },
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
        var response = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
            "Waits for a bright lamp", null, SeededWorkflow.WellFormed(definition), null, """[{"name":"outcome","type":"String"}]"""));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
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
            PluginTypeId);
    }

    private async Task<Lamp> SeedLampAsync(int mainBrightness, int backupBrightness, FailoverPolicy policy)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;
        var deviceId = Guid.NewGuid();
        var mainInstance = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Main", false, now);
        var backupInstance = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Backup", false, now);
        database.PluginInstances.AddRange(mainInstance, backupInstance);
        var main = new DeviceSource(mainInstance.Id, $"main-{deviceId:N}", nameof(DeviceType.Light), "1.0", now);
        var backup = new DeviceSource(backupInstance.Id, $"backup-{deviceId:N}", nameof(DeviceType.Light), "1.0", now);
        var device = new LogicalDevice(deviceId, nameof(DeviceType.Light), "lamp", roomId: null, main, now);
        device.AttachSource(backup, now);
        device.SetFailoverPolicy(policy, now);
        device.RecordSourceHealth(main.Id, SourceHealth.Online, now);
        device.RecordSourceHealth(backup.Id, SourceHealth.Online, now);
        database.LogicalDevices.Add(device);
        await database.SaveChangesAsync();
        database.DeviceCurrentStates.AddRange(StateOf(main, mainBrightness, now), StateOf(backup, backupBrightness, now));
        await database.SaveChangesAsync();
        await factory.WaitForDeviceNameAsync(deviceId, "lamp");
        return new Lamp(deviceId, mainInstance.Id, main.Id, main.ExternalId, backupInstance.Id, backup.Id, backup.ExternalId);
    }

    private static DeviceCurrentState StateOf(DeviceSource source, int brightness, DateTimeOffset now)
    {
        var state = new LightDevice(Guid.NewGuid(), source.ExternalId, "lamp", Online: true, LastUpdateUtc: now, IsOn: true, Brightness: brightness);
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Light, [new CapabilityAvailability(Key, CapabilityKind.Number, true, Key)]);
        return new DeviceCurrentState(
            source.Id,
            JsonDocument.Parse("{}"),
            now,
            now,
            JsonSerializer.SerializeToDocument(state, state.GetType(), StateOptions),
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options));
    }

    private sealed record Lamp(
        Guid DeviceId, Guid MainInstanceId, Guid MainSourceId, string MainExternalId,
        Guid BackupInstanceId, Guid BackupSourceId, string BackupExternalId);
}
