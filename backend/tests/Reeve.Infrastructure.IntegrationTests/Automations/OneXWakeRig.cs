using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

internal sealed record OneXWakeRig(
    WorkflowEngine Engine, WorkflowSuspensionWaker Waker, ReeveWorkflowWakeSource Source, IWorkflowSuspensionResumeStore Store)
{
    public static IServiceScopeFactory ScopesOver(string dbName, ReeveDbContext db, bool withAuthorization)
    {
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>();
        services.AddScoped(_ => TestWorkflowEngine.NoCapabilities);
        if (withAuthorization)
        {
            services.AddScoped<IAuthorizationService>(provider =>
            {
                var scoped = provider.GetRequiredService<ReeveDbContext>();
                return new AuthorizationService(scoped, AccessViews.Over(scoped), HomeConfigs.Over(scoped), new TestClock(DateTimeOffset.UtcNow));
            });
        }

        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    public static OneXWakeRig Wire(
        IServiceScopeFactory scopeFactory, IWorkflowBlockFactory block, WorkflowSuspensionKind kind, string replicaId,
        TimeSpan? retakeAbandonedTakesAfter = null)
    {
        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions { ReplicaId = replicaId }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create());
        var registry = new WorkflowBlockRegistry([block], [], true);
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
            Kinds = [kind],
            PollInterval = TimeSpan.FromMinutes(5),
            RetakeAbandonedTakesAfter = retakeAbandonedTakesAfter,
            ExpressionNamespaces = [ReeveExpressionNamespaces.Trigger],
            NamespaceScopeFactory = scopeFactory,
        };
        var waker = new WorkflowSuspensionWaker(
            store, resumer, NullLogger.Instance, TestWorkflowEngine.Compiler(scopeFactory, registry), wakeOptions, helperResolver: null,
            scopes: new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory(scopeFactory));

        var source = new ReeveWorkflowWakeSource(store, NullLogger<ReeveWorkflowWakeSource>.Instance);
        return new OneXWakeRig(engine, waker, source, store);
    }
}
