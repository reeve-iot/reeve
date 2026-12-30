using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

public sealed class GatedRunStoreFactory : ReeveApiFactory
{
    internal RunStoreGate Gate { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            var registered = services.Single(descriptor => descriptor.ServiceType == typeof(IMachineRunStore));
            services.Remove(registered);
            services.AddSingleton<IMachineRunStore>(provider => new GatedMachineRunStore(
                (IMachineRunStore)(registered.ImplementationInstance
                    ?? registered.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!)),
                Gate));
        });
    }
}

internal sealed class RunStoreGate
{
    private volatile Watched? watched;

    public void Watch(string propertyKey, bool holdFirstPark) => watched = new Watched(propertyKey, holdFirstPark);

    public Task ParkReached => Current.ParkReached.Task;

    public Task ParkCommitted => Current.ParkCommitted.Task;

    public void Release() => watched?.Release.TrySetResult();

    public void Reset()
    {
        Release();
        watched = null;
    }

    public async Task<MachineRunCommitResult> CommitAsync(
        IMachineRunStore inner, MachineRunCommit commit, CancellationToken cancellationToken)
    {
        var current = watched;
        if (current is null || commit.Target is not MachineRunTarget.Parked parked || !parked.Keys.Contains(current.PropertyKey))
            return await inner.CommitAsync(commit, cancellationToken);

        if (current.TakeHold())
        {
            current.ParkReached.TrySetResult();
            await current.Release.Task.WaitAsync(cancellationToken);
        }

        var result = await inner.CommitAsync(commit, cancellationToken);
        if (result is MachineRunCommitResult.Committed)
            current.ParkCommitted.TrySetResult();
        return result;
    }

    private Watched Current => watched ?? throw new InvalidOperationException("The gate watches no property key.");

    private sealed class Watched(string propertyKey, bool holdFirstPark)
    {
        private int holdsLeft = holdFirstPark ? 1 : 0;

        public string PropertyKey { get; } = propertyKey;

        public TaskCompletionSource ParkReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ParkCommitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TakeHold() => Interlocked.Exchange(ref holdsLeft, 0) == 1;
    }
}

internal sealed class GatedMachineRunStore(IMachineRunStore inner, RunStoreGate gate) : IMachineRunStore
{
    public Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default) =>
        gate.CommitAsync(inner, commit, cancellationToken);

    public Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(
        IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        inner.FindWaitersAsync(keys, cancellationToken);

    public Task AdmitAsync(MachineRunAdmission admission, CancellationToken cancellationToken = default) =>
        inner.AdmitAsync(admission, cancellationToken);

    public Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
        inner.StartAsync(admission, now, opening, cancellationToken);

    public Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook? book,
        CancellationToken cancellationToken) =>
        inner.StartAsync(admission, now, opening, book, cancellationToken);

    public Task<MachineRunDecision> DecideAsync(
        Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
        inner.DecideAsync(executionId, now, opening, cancellationToken);

    public Task<MachineRunPromotion> PromoteAsync(
        Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
        inner.PromoteAsync(workflowId, now, opening, cancellationToken);

    public Task<MachineRunCancellation> CancelPendingAsync(Guid executionId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        inner.CancelPendingAsync(executionId, now, cancellationToken);

    public Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default) =>
        inner.FindAsync(executionId, cancellationToken);

    public Task<IReadOnlyList<MachineRunRow>> ListUnfinishedAsync(Guid? workflowId, CancellationToken cancellationToken = default) =>
        inner.ListUnfinishedAsync(workflowId, cancellationToken);

    public Task<MachineRunPage> ListAsync(MachineRunQuery query, CancellationToken cancellationToken = default) =>
        inner.ListAsync(query, cancellationToken);

    public Task<IReadOnlyList<MachineRunPinned>> FindPinnedAsync(
        IReadOnlyCollection<Guid>? versionIds, IReadOnlyCollection<Guid>? workflowIds, CancellationToken cancellationToken = default) =>
        inner.FindPinnedAsync(versionIds, workflowIds, cancellationToken);
}

[Collection("IntegrationTests")]
public sealed class WaitForPropertyMissedChangeTests : IClassFixture<GatedRunStoreFactory>, IDisposable
{
    private const string Key = "light.brightness";
    private const string PluginTypeId = "test-plugin";

    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MissedWakeGuard = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions StateOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly GatedRunStoreFactory factory;
    private readonly HttpClient client;

    public WaitForPropertyMissedChangeTests(GatedRunStoreFactory factory)
    {
        this.factory = factory;
        factory.Gate.Reset();
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        factory.Gate.Reset();
        factory.Clock.Reset();
        client.Dispose();
    }

    [Fact]
    public async Task A_report_between_the_read_and_the_park_wakes_the_run()
    {
        await factory.SeedHouseholdMemberAsync();
        var light = await SeedLightAsync(brightness: 10);
        var workflowId = await CreateAsync(light.DeviceId);
        factory.Gate.Watch(WaitKey(light), holdFirstPark: true);
        await using var sink = CreateSink(light);

        var executing = client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        await AwaitAsync(factory.Gate.ParkReached, "The run did not reach the commit of its park.");
        var published = PublishedWaitingRuns(light);
        await ReportAsync(sink, light, brightness: 50);
        var found = await AwaitAsync(published, "The report did not reach the typed feed.");
        found.Should().BeEmpty("the park is not committed yet");
        factory.Gate.Release();
        await AwaitAsync(factory.Gate.ParkCommitted, "The park was not committed after its release.");
        await AssertExecutedAsync(executing);

        MachineRunState finished;
        try
        {
            finished = await MachineRunProbe.FinishedAsync(factory.Services, workflowId).WaitAsync(MissedWakeGuard);
        }
        catch (TimeoutException exception)
        {
            var runs = await MachineRunProbe.RunsOfAsync(factory.Services, workflowId);
            var stored = await StoredBrightnessAsync(light);
            throw new TimeoutException(
                $"The report was missed: the run did not finish. Runs: {string.Join(", ", runs)}. "
                + $"Stored brightness in core.device_current_states: {stored}, and the predicate is '${{value}} > 20'.",
                exception);
        }

        await AssertSatisfiedAsync(finished);
    }

    [Fact]
    public async Task A_report_after_the_park_wakes_the_run()
    {
        await factory.SeedHouseholdMemberAsync();
        var light = await SeedLightAsync(brightness: 10);
        var workflowId = await CreateAsync(light.DeviceId);
        factory.Gate.Watch(WaitKey(light), holdFirstPark: false);
        await using var sink = CreateSink(light);

        await AssertExecutedAsync(client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { }));
        await AwaitAsync(factory.Gate.ParkCommitted, "The run did not commit its park.");
        var parked = await MachineRunProbe.ParkedAsync(factory.Services, workflowId);
        await AwaitAsync(AttachedAsync(light, parked.ExecutionId), "The run did not attach to the device grain.");
        var published = PublishedWaitingRuns(light);
        await ReportAsync(sink, light, brightness: 50);
        var found = await AwaitAsync(published, "The report did not reach the typed feed.");
        found.Should().ContainSingle().Which.ExecutionId.Should().Be(parked.ExecutionId);

        await AssertSatisfiedAsync(await MachineRunProbe.FinishedAsync(factory.Services, workflowId));
    }

    private Task<IReadOnlyList<WaitingRun>> PublishedWaitingRuns(SeededLight light)
    {
        var published = new TaskCompletionSource<IReadOnlyList<WaitingRun>>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Services.GetRequiredService<InfrastructureTypedDeviceStateFeed>().SubscribeCanonical((snapshot, _, stamp, _) =>
        {
            if (snapshot.LogicalDeviceId == light.DeviceId)
                published.TrySetResult(stamp.WaitingRuns);
            return Task.CompletedTask;
        });
        return published.Task;
    }

    private async Task AttachedAsync(SeededLight light, Guid executionId)
    {
        var states = factory.Services.GetRequiredService<ILiveDeviceStates>();
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!(await states.ReadAsync([new AskedDevice(light.DeviceId, [])], bound.Token))[light.DeviceId]
                   .WaitingRuns.Any(run => run.ExecutionId == executionId))
        {
            await Task.Delay(50, bound.Token);
        }
    }

    private static string WaitKey(SeededLight light) => $"{light.DeviceId:D}/{Key}";

    private static async Task AwaitAsync(Task signal, string failure)
    {
        try
        {
            await signal.WaitAsync(HangGuard);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException(failure, exception);
        }
    }

    private static async Task<T> AwaitAsync<T>(Task<T> signal, string failure)
    {
        await AwaitAsync((Task)signal, failure);
        return await signal;
    }

    private static async Task AssertExecutedAsync(Task<HttpResponseMessage> executing)
    {
        var executed = await AwaitAsync(executing, "The execute request did not return.");
        executed.StatusCode.Should().Be(HttpStatusCode.OK, await executed.Content.ReadAsStringAsync());
    }

    private async Task AssertSatisfiedAsync(MachineRunState finished)
    {
        finished.Outcome.Should().Be("Completed");
        (await MachineRunProbe.HistoryAsync(factory.Services, finished.ExecutionId)).OutputsJson
            .Should().Contain("satisfied");
    }

    private InfrastructureDeviceEventSink CreateSink(SeededLight light)
    {
        var services = factory.Services;
        return new InfrastructureDeviceEventSink(
            light.InstanceId,
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<DeviceIngestViewCache>(),
            services.GetRequiredService<InfrastructureDeviceStateFeed>(),
            services.GetRequiredService<InfrastructureTypedDeviceStateFeed>(),
            services.GetRequiredService<InfrastructureDeviceEventFeed>(),
            factory.Clock,
            services.GetRequiredService<ILogger<InfrastructureDeviceEventSink>>(),
            PluginTypeId);
    }

    private Task ReportAsync(InfrastructureDeviceEventSink sink, SeededLight light, int brightness)
    {
        factory.Clock.UtcNow += TimeSpan.FromSeconds(1);
        var state = new LightDevice(
            light.DeviceId, light.ExternalId, "Lamp", Online: true, LastUpdateUtc: factory.Clock.UtcNow,
            IsOn: true, Brightness: brightness);
        return sink.DeviceStateChangedAsync(light.ExternalId, state, null, CancellationToken.None);
    }

    private async Task<int> StoredBrightnessAsync(SeededLight light)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var stored = await db.DeviceCurrentStates.AsNoTracking().SingleAsync(state => state.DeviceSourceId == light.SourceId);
        return stored.TypedStateJson!.RootElement.EnumerateObject()
            .Single(property => property.Name.Equals("brightness", StringComparison.OrdinalIgnoreCase))
            .Value.GetInt32();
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
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("WaitForProperty missed change", null, SeededWorkflow.WellFormed(definition), null, """[{"name":"outcome","type":"String"}]"""));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    private async Task<SeededLight> SeedLightAsync(int brightness)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;
        var deviceId = Guid.NewGuid();
        var instance = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Test Plugin", false, now);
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
        return new SeededLight(deviceId, instance.Id, source.Id, source.ExternalId);
    }

    private sealed record SeededLight(Guid DeviceId, Guid InstanceId, Guid SourceId, string ExternalId);
}
