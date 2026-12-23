using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

internal static class FiresForTests
{
    public static ServiceProvider Services(string connectionString) =>
        new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString).UseTimescaleDb())
            .AddWorkflowContextOver(connectionString)
            .AddScoped(_ => Substitute.For<IAuditWriter>())
            .AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>()
            .AddScoped(_ => TestWorkflowEngine.NoCapabilities)
            .AddLogging()
            .BuildServiceProvider();

    public static AutomationFires Over(
        IServiceScopeFactory scopes,
        IAutomationRunStarts runStarts,
        IWorkflowRunWaker? waker = null,
        IHostApplicationLifetime? lifetime = null) =>
        new(
            new TriggerMarks(scopes, TimeProvider.System),
            TestMatchGate.Over(scopes),
            waker ?? new OneXRunWaker(TestWakeSource.Over()),
            runStarts,
            Notes(scopes),
            TestDomainMetrics.Create(),
            Options.Create(new WorkflowOptions()),
            lifetime ?? new TestHostApplicationLifetime(),
            NullLogger<AutomationFires>.Instance);

    public static async Task FireAsync(
        ReeveDbContext db,
        IServiceScopeFactory scopes,
        ReeveWorkflowWakeSource wakeSource,
        Guid triggerId,
        IReadOnlyDictionary<string, object?> payload)
    {
        var trigger = await db.AutomationTriggers.AsNoTracking().SingleAsync(row => row.Id == triggerId);
        using var fires = Over(scopes, AcceptEveryStart(), new OneXRunWaker(wakeSource));
        await fires.FireAsync(
            new AutomationFire(
                trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow, payload, null, null),
            CancellationToken.None);
    }

    private static IAutomationRunStarts AcceptEveryStart()
    {
        var starts = Substitute.For<IAutomationRunStarts>();
        starts.StartAsync(Arg.Any<AutomationRunStart>(), Arg.Any<CancellationToken>())
            .Returns(AutomationFireResult.Started);
        return starts;
    }

    public static DroppedPayloadKeyNotes Notes(IServiceScopeFactory scopes) =>
        new(scopes, new TestClock(DateTimeOffset.UtcNow), NullLogger<DroppedPayloadKeyNotes>.Instance);
}
