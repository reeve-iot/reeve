using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Debug;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDebugWithoutTransportTests
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyInputs =
        new Dictionary<string, object?>();

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> EmptyOutputs =
        new Dictionary<string, IReadOnlyDictionary<string, object?>>();

    private sealed class DictionaryBlobStore : IWorkflowDebugBlobStore
    {
        private readonly ConcurrentDictionary<string, byte[]> blobs = new();

        public Task PutBytesAsync(string key, byte[] content, CancellationToken cancellationToken = default)
        {
            blobs[key] = content;
            return Task.CompletedTask;
        }

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(blobs.TryGetValue(key, out var bytes) ? bytes : null);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            blobs.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options);
        public void Dispose() { }
    }

    private static IWorkflowMetrics CreateMetrics()
        => new ReeveWorkflowMetrics(new DomainMetrics(new NoOpMeterFactory()));

    private static (WorkflowDebugSessionService service, string dbName) CreateBareHostService()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddWorkflowContextOver(dbName);
        services.AddScoped(_ => Substitute.For<IAuditWriter>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var service = new WorkflowDebugSessionService(
            scopeFactory,
            new NullWorkflowDebugNotifier(),
            CreateMetrics(),
            Substitute.For<IWorkflowAuditSink>(),
            new DictionaryBlobStore(),
            Options.Create(new WorkflowDebugOptions()),
            NullLogger<WorkflowDebugSessionService>.Instance,
            clusterSignal: null,
            channels: null);

        return (service, dbName);
    }

    private static (Guid userId, Guid workflowId) SeedWorkflow(string dbName)
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options;
        using var db = new ReeveDbContext(opts);
        var userId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        db.Users.Add(new User(userId, $"user-{userId:N}", "Test", null, UserStatus.Active, false));
        db.WorkflowStore().Workflows.Add(SeededWorkflow.New(
            workflowId, "Transport-free debug", null, "{}", null, null, true, userId, DateTimeOffset.UtcNow, null));
        db.SaveBoth();
        return (userId, workflowId);
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static async Task Released(Task parked, string because)
    {
        var release = async () => await parked.WaitAsync(Bound);
        await release.Should().NotThrowAsync(because);
    }

    private static async Task<WorkflowDebugSessionResponse> WaitForStatusAsync(
        IWorkflowDebugSessionService service, Guid sessionId, string status)
    {
        WorkflowDebugSessionResponse? last = null;
        try
        {
            await Spin.UntilAsync(async () => (last = await service.GetAsync(sessionId))?.Status == status, Bound);
        }
        catch (TimeoutException)
        {
        }

        last.Should().NotBeNull();
        last!.Status.Should().Be(status, "the session never reached this state within the wait");
        return last;
    }

    [Fact]
    public async Task A_host_with_no_transport_can_drive_a_run_from_first_breakpoint_to_kill()
    {
        var (service, dbName) = CreateBareHostService();
        var (userId, workflowId) = SeedWorkflow(dbName);

        var session = await service.CreateAsync(workflowId, userId);
        session.Status.Should().Be("Idle");

        var executionLogId = Guid.NewGuid();
        await service.SetBreakpointsAsync(session.Id, ["n2", "n3"]);
        await service.BindToExecutionAsync(session.Id, executionLogId);
        await service.MarkRunningAsync(session.Id);

        var hook = new WorkflowDebugHook(
            session.Id, executionLogId, ["n2", "n3"], service, new NullWorkflowDebugNotifier(),
            CreateMetrics(), NullLogger<WorkflowDebugSessionService>.Instance);
        service.RegisterExecutionHook(executionLogId, hook);

        var n1 = hook.OnNodeAsync("n1", EmptyInputs, EmptyOutputs, CancellationToken.None);
        n1.IsCompleted.Should().BeTrue("a node with no breakpoint must not park the run");
        await n1;

        var n2 = hook.OnNodeAsync("n2", EmptyInputs, EmptyOutputs, CancellationToken.None);
        n2.IsCompleted.Should().BeFalse("the run must park on the breakpoint");
        await WaitForStatusAsync(service, session.Id, "Paused");

        await service.StepAsync(session.Id);
        await Released(n2, "Step must release the run parked on the breakpoint");

        (await service.GetSnapshotsAsync(session.Id)).Should()
            .NotBeEmpty("the pause captured state, and it must read back without a transport to carry it");

        var n3 = hook.OnNodeAsync("n3", EmptyInputs, EmptyOutputs, CancellationToken.None);
        n3.IsCompleted.Should().BeFalse("the second breakpoint must park the run too");
        await WaitForStatusAsync(service, session.Id, "Paused");

        await service.ResumeAsync(session.Id, userId);
        await Released(n3, "Resume must release the run parked on the second breakpoint");

        var n4 = hook.OnNodeAsync("n2", EmptyInputs, EmptyOutputs, CancellationToken.None);
        n4.IsCompleted.Should().BeFalse("the run parked again on a node that is still a breakpoint");
        await WaitForStatusAsync(service, session.Id, "Paused");

        await service.KillAsync(session.Id, userId, "transport-free kill");
        var killed = async () => await n4.WaitAsync(Bound);
        await killed.Should().ThrowAsync<OperationCanceledException>(
            "Kill must cancel the parked run without any transport in the loop");
    }

    [Fact]
    public async Task A_run_cancelled_from_outside_does_not_poison_the_next_park_on_that_session()
    {
        var (service, dbName) = CreateBareHostService();
        var (userId, workflowId) = SeedWorkflow(dbName);
        var session = await service.CreateAsync(workflowId, userId);
        await service.BindToExecutionAsync(session.Id, Guid.NewGuid());
        await service.MarkRunningAsync(session.Id);
        await service.UpdateSessionStateAsync(session.Id, WorkflowDebugSessionStatus.Paused, null);

        using var external = new CancellationTokenSource();
        var firstPark = service.WaitForCommandAsync(session.Id, external.Token);

        await external.CancelAsync();
        var cancelled = async () => await firstPark.WaitAsync(Bound);
        await cancelled.Should().ThrowAsync<OperationCanceledException>(
            "the park must end with the run the host cancelled");

        var secondPark = service.WaitForCommandAsync(session.Id, CancellationToken.None);
        secondPark.IsCompleted.Should().BeFalse(
            "a fresh park must wait for a command of its own, not inherit the cancelled one");

        await service.ResumeAsync(session.Id, userId);
        await Released(secondPark, "Resume must release a park taken after an external cancellation");
    }
}
