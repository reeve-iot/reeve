using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Generations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

internal static class FiresForTests
{
    public static ServiceProvider Services(string connectionString, params IInterceptor[] interceptors) =>
        new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options =>
                options.UseNpgsql(connectionString).UseTimescaleDb().AddInterceptors(interceptors))
            .AddScoped(_ => WorkflowContextForTests.Over(connectionString, interceptors))
            .AddScoped(_ => Substitute.For<IAuditWriter>())
            .AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>()
            .AddScoped(_ => TestWorkflowCompiler.NoCapabilities)
            .AddLogging()
            .BuildServiceProvider();

    public static AutomationFires Over(
        IServiceScopeFactory scopes,
        IAutomationRunStarts runStarts,
        IWorkflowRunWaker? waker = null,
        IHostApplicationLifetime? lifetime = null,
        IConfigView<AutomationState>? automations = null,
        IWorkflowOwnerDeviceView? ownerDeviceView = null) =>
        new(
            new TriggerMarks(scopes, TimeProvider.System),
            TestMatchGate.Over(scopes, ownerDeviceView, automations),
            waker ?? new NothingWaiting(),
            runStarts,
            Notes(scopes),
            TestDomainMetrics.Create(),
            Options.Create(new WorkflowOptions()),
            lifetime ?? new TestHostApplicationLifetime(),
            NullLogger<AutomationFires>.Instance);

    public static DroppedPayloadKeyNotes Notes(IServiceScopeFactory scopes) =>
        new(scopes, new TestClock(DateTimeOffset.UtcNow), NullLogger<DroppedPayloadKeyNotes>.Instance);

    private sealed class NothingWaiting : IWorkflowRunWaker
    {
        public Task<IReadOnlyList<Guid>> FireAsync(
            Guid triggerId,
            Func<IReadOnlyDictionary<string, object?>?> payload,
            Func<bool> shouldWake,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<int> ReportAsync(
            Guid deviceId,
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
            IReadOnlyList<WaitingRun> waitingRuns,
            IWorkflowOwnerDeviceView ownerDeviceView,
            CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }
}
