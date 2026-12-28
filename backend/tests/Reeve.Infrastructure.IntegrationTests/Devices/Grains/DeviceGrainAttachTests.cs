using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceGrainAttachTests : IAsyncLifetime
{
    private const string Property = PropertyWaitBlock.Temperature;

    private WorkflowRunWorld world = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_run_that_attaches_after_its_park_is_resumed_with_the_value_reported_before_it_parked()
    {
        var kernels = new OpenKernels();
        var device = PropertyWaitBlock.Device;
        world = await WorkflowRunWorld.StartAsync(0, [("w", PropertyWaitBlock.NumberTypeId)], new WorkflowRunWorldSettings
        {
            Services = services =>
            {
                DeviceRows.AddDeviceServices(services, DeviceRows.Pooled(world.Cluster.ConnectionString));
                services.AddSingleton<IWorkflowRunKernels>(provider =>
                    new RecordingKernels(provider.GetRequiredService<WorkflowRunKernels>(), kernels));
                services.AddSingleton<IMachineRunStore>(provider => new AttachingStore(
                    new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>()),
                    kernels,
                    () => world.Cluster.Silos[0].Grains.GetGrain<IDeviceGrain>(device)));
            },
        });
        var source = (await DeviceRows.AddDeviceAsync(world.Cluster.ConnectionString, device, [null]))[0];
        await world.Cluster.AddSiloAsync();
        var reported = await world.Cluster.Silos[0].Grains.GetGrain<IDeviceGrain>(device).ReportAsync(
            [new DeviceReport(source, null, DeviceRows.Typed(21.5, DeviceRows.Start), DeviceRows.Start, null, [Property])]);
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();
        var finished = await world.FinishedAsync(id);

        reported.Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.Accepted>();
        finished.Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Resumed.Should().ContainSingle().Which.Should().Contain("\"value\":21.5");
    }

    private sealed class OpenKernels
    {
        private readonly ConcurrentDictionary<Guid, IWorkflowRunKernel> kernels = new();

        public void Opened(Guid executionId, IWorkflowRunKernel kernel) => kernels[executionId] = kernel;

        public IWorkflowRunKernel Of(Guid executionId) => kernels[executionId];
    }

    private sealed class RecordingKernels(IWorkflowRunKernels inner, OpenKernels open) : IWorkflowRunKernels
    {
        public bool HostEligible => inner.HostEligible;

        public TimeProvider Clock => inner.Clock;

        public IWorkflowRunKernel Open(Guid executionId, IMachineWakeScheduler schedule, TimeSpan retryInterval)
        {
            var kernel = inner.Open(executionId, schedule, retryInterval);
            open.Opened(executionId, kernel);
            return kernel;
        }
    }

    private sealed class AttachingStore(IMachineRunStore inner, OpenKernels kernels, Func<IDeviceGrain> device) : IMachineRunStore
    {
        public async Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default)
        {
            var result = await inner.CommitAsync(commit, cancellationToken);
            if (commit.Target is MachineRunTarget.Parked parked && result is MachineRunCommitResult.Committed committed)
            {
                var key = $"{PropertyWaitBlock.Device:D}/{Property}";
                if (parked.Keys.Contains(key))
                {
                    var held = await device().AttachAsync(new WaitingRun(
                        commit.ExecutionId, Property, committed.Row.WaitSequence, committed.Row.OwnerUserId));
                    var value = DeviceRows.TemperatureOf(held.Single().TypedStateJson!);
                    kernels.Of(commit.ExecutionId).Deliver(new MachineRunDelivery(
                        key,
                        committed.Row.WaitSequence,
                        null,
                        new Dictionary<string, object?> { [WaitForPropertyBlockFactory.ValueVariable] = value }));
                }
            }

            return result;
        }

        public Task AdmitAsync(MachineRunAdmission admission, CancellationToken cancellationToken = default) =>
            inner.AdmitAsync(admission, cancellationToken);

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

        public Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
            inner.FindWaitersAsync(keys, cancellationToken);
    }
}
