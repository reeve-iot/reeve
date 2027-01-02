using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Changes;
using ReeveWorkflow.Core.Hosting;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class WorkflowContextForTests
{
    internal static WorkflowDbContext SharingStoreWith(ReeveDbContext host) =>
        Over(host.Database.GetConnectionString()!);

    private static readonly ConditionalWeakTable<ReeveDbContext, Companion> Companions = new();

    private sealed record Companion(DbContextId Lease, WorkflowDbContext Context);

    internal static WorkflowDbContext WorkflowStore(this ReeveDbContext host)
    {
        if (Companions.TryGetValue(host, out var existing))
        {
            if (existing.Lease == host.ContextId)
                return existing.Context;

            existing.Context.Dispose();
            Companions.Remove(host);
        }

        var companion = SharingStoreWith(host);
        Companions.Add(host, new Companion(host.ContextId, companion));
        return companion;
    }

    internal static async Task SaveBothAsync(this ReeveDbContext host)
    {
        await host.WorkflowStore().SaveChangesAsync();
        await host.SaveChangesAsync();
    }

    internal static void SaveBoth(this ReeveDbContext host)
    {
        host.WorkflowStore().SaveChanges();
        host.SaveChanges();
    }

    internal static void ClearBoth(this ReeveDbContext host)
    {
        host.ChangeTracker.Clear();
        host.WorkflowStore().ChangeTracker.Clear();
    }

    internal static ReeveWorkflow.Editor.IWorkflowEditorTransaction TransactionFor(ReeveDbContext host) =>
        new ReeveWorkflowEditorTransaction(host, host.WorkflowStore(), CompanionsFor(host));

    private static readonly ConditionalWeakTable<ReeveDbContext, WorkflowWriteCompanionSlot> CompanionSlots = new();

    internal static Reeve.Infrastructure.Automations.WorkflowExpressionNames NamesFor(ReeveDbContext host) =>
        new(host, Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(),
            Substitute.For<Reeve.Application.Authorization.ICurrentUserAccessor>(),
            NoDevices(),
            NoHelpers());

    private static Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Devices.Reconciling.DeviceState> NoDevices()
    {
        var devices = Substitute.For<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Devices.Reconciling.DeviceState>>();
        devices.Current.Returns(Reeve.Infrastructure.Devices.Reconciling.DeviceState.Load([]));
        return devices;
    }

    private static Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Helpers.Reconciling.HelperState> NoHelpers()
    {
        var helpers = Substitute.For<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Helpers.Reconciling.HelperState>>();
        helpers.Current.Returns(Reeve.Infrastructure.Helpers.Reconciling.HelperState.Load([], []));
        return helpers;
    }

    internal static WorkflowWriteCompanionSlot CompanionsFor(ReeveDbContext host) =>
        CompanionSlots.GetValue(host, _ => new WorkflowWriteCompanionSlot());

    internal static Reeve.Infrastructure.Automations.WorkflowSettlements SettlementsFor(
        ReeveDbContext host,
        Reeve.Infrastructure.BusinessEvents.IBusinessEvents? events = null,
        Reeve.Application.Abstractions.ISystemClock? clock = null,
        params Reeve.Application.Devices.ModelFindings.IDeviceReferenceSource[] sources)
    {
        var raised = events ?? Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>();
        var workflows = host.WorkflowStore();
        return new(host, workflows,
            sources.Length > 0 ? sources :
            [
                new Reeve.Infrastructure.Devices.ModelFindings.WorkflowReferenceSource(host, workflows),
                new Reeve.Infrastructure.Devices.ModelFindings.AutomationTriggerReferenceSource(host),
                new Reeve.Infrastructure.Devices.ModelFindings.AutomationInputReferenceSource(host, workflows),
            ],
            new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(host, raised), raised,
            clock ?? new TestClock(DateTimeOffset.UtcNow), CompanionsFor(host));
    }

    internal static ReeveWorkflow.Editor.IWorkflowEditor EditorFor(
        ReeveDbContext host,
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks,
        Reeve.Application.Abstractions.ISystemClock? clock = null,
        ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec? codec = null,
        ReeveWorkflow.Editor.IWorkflowEditorTransaction? transaction = null,
        WorkflowDbContext? workflowContext = null) =>
        new ReeveWorkflow.Editor.WorkflowEditor(
            workflowContext ?? host.WorkflowStore(),
            transaction ?? TransactionFor(host),
            Reeve.Tests.Shared.TestWorkflowCompiler.CompilerOver(workflowContext ?? host.WorkflowStore(), blocks),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, codec),
            clock is null ? null : new HostClock(clock),
            blocks);

    internal static Reeve.Infrastructure.Automations.WorkflowDraftPublisher DraftPublisherFor(
        ReeveDbContext host,
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks,
        ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec? codec = null) =>
        new(host.WorkflowStore(), EditorFor(host, blocks, codec: codec), SettlementsFor(host),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Automations.WorkflowDraftPublisher>.Instance);

    private sealed class HostClock(Reeve.Application.Abstractions.ISystemClock clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.UtcNow;
    }

    internal static IWorkflowCatalog CatalogOver(
        ReeveDbContext host, Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks,
        ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec? codec = null) =>
        new WorkflowCatalog(host.WorkflowStore(), blocks,
            Reeve.Tests.Shared.TestWorkflowCompiler.CompilerOver(host.WorkflowStore(), blocks),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, codec));

    internal static WorkflowDbContext Over(
        string connectionString, params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors) =>
        new(Options(connectionString).AddInterceptors(interceptors).Options);

    internal static WorkflowDbContext Watched(string connectionString, ChangeInterceptor interceptor)
    {
        var options = Options(connectionString);
        new WorkflowContextInterceptors([interceptor, BulkWriteTagger.Shared]).Configure(options);
        return new WorkflowDbContext(options.Options);
    }

    private static DbContextOptionsBuilder<WorkflowDbContext> Options(string connectionString) =>
        new DbContextOptionsBuilder<WorkflowDbContext>()
            .WithApplicationServices()
            .UseNpgsql(connectionString)
            .UseWorkflowPostgreSqlSchema();

    internal static IServiceCollection AddWorkflowContextOver(
        this IServiceCollection services, string connectionString) =>
        services.AddScoped(_ => Over(connectionString));

    internal static void ServedBy(
        IServiceProvider substitute, ReeveDbContext host,
        params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
    {
        substitute.GetService(typeof(ReeveDbContext)).Returns(host);
        substitute.GetService(typeof(WorkflowDbContext)).Returns(
            interceptors.Length == 0
                ? host.WorkflowStore()
                : Over(host.Database.GetConnectionString()!, interceptors));

        substitute.GetService(typeof(IWorkflowAuthorization)).Returns(
            _ => new ReeveWorkflowAuthorization((IAuthorizationService)substitute.GetService(typeof(IAuthorizationService))!));
        substitute.GetService(typeof(IWorkflowAuditSink)).Returns(
            _ => new ReeveWorkflowAuditSink(
                (IAuditWriter)substitute.GetService(typeof(IAuditWriter))!,
                NullLogger<ReeveWorkflowAuditSink>.Instance));
    }
}
