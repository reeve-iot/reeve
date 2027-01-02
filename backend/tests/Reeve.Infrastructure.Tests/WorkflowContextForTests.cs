using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using Microsoft.EntityFrameworkCore.InMemory.Infrastructure.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Tests;

internal static class WorkflowContextForTests
{
    internal static WorkflowDbContext SharingStoreWith(ReeveDbContext host)
    {
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>();

        var inMemory = host.GetService<IDbContextOptions>().FindExtension<InMemoryOptionsExtension>();
        if (inMemory is not null)
        {
            builder.UseInMemoryDatabase(inMemory.StoreName!)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning));
        }
        else
        {
            builder.UseNpgsql(host.Database.GetConnectionString());
        }

        return new WorkflowDbContext(builder.Options);
    }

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

    internal static ReeveWorkflow.Editor.IWorkflowEditorTransaction TransactionFor(ReeveDbContext host) =>
        new ReeveWorkflowEditorTransaction(host, host.WorkflowStore(), CompanionsFor(host));

    private static readonly ConditionalWeakTable<ReeveDbContext, WorkflowWriteCompanionSlot> CompanionSlots = new();

    internal static Reeve.Infrastructure.Automations.WorkflowExpressionNames NamesFor(ReeveDbContext host) =>
        new(host, Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(),
            Substitute.For<Reeve.Application.Authorization.ICurrentUserAccessor>(),
            Substitute.For<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Devices.Reconciling.DeviceState>>(),
            NoHelpers());

    private static Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Helpers.Reconciling.HelperState> NoHelpers()
    {
        var helpers = Substitute.For<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Helpers.Reconciling.HelperState>>();
        helpers.Current.Returns(Reeve.Infrastructure.Helpers.Reconciling.HelperState.Load([], []));
        return helpers;
    }

    internal static WorkflowWriteCompanionSlot CompanionsFor(ReeveDbContext host) =>
        CompanionSlots.GetValue(host, _ => new WorkflowWriteCompanionSlot());

    internal static Reeve.Infrastructure.Automations.WorkflowSettlements SettlementsFor(ReeveDbContext host) =>
        new(host, host.WorkflowStore(), [], Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(), CompanionsFor(host));

    internal static ReeveWorkflow.Editor.IWorkflowEditor EditorFor(
        ReeveDbContext host,
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks,
        Reeve.Application.Abstractions.ISystemClock? clock = null) =>
        new ReeveWorkflow.Editor.WorkflowEditor(
            host.WorkflowStore(),
            TransactionFor(host),
            Reeve.Tests.Shared.TestWorkflowCompiler.CompilerOver(host.WorkflowStore(), blocks),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null),
            clock is null ? null : new HostClock(clock),
            blocks);

    internal static ReeveWorkflow.Editor.IWorkflowEditor EditorInHostTransactionFor(
        ReeveDbContext host,
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks,
        Reeve.Application.Abstractions.ISystemClock? clock = null) =>
        new ReeveWorkflow.Editor.WorkflowEditor(
            host.WorkflowStore(),
            new InHostTransaction(),
            Reeve.Tests.Shared.TestWorkflowCompiler.CompilerOver(host.WorkflowStore(), blocks),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null),
            clock is null ? null : new HostClock(clock),
            blocks);

    private sealed class InHostTransaction : ReeveWorkflow.Editor.IWorkflowEditorTransaction
    {
        public bool JoinsAnotherTransaction => true;

        public Task<ReeveWorkflow.Editor.IWorkflowEditorTransactionScope> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ReeveWorkflow.Editor.IWorkflowEditorTransactionScope>(new Joined());

        public Task<ReeveWorkflow.Editor.IWorkflowEditorTransactionScope> BeginAsync(
            ReeveWorkflow.Editor.WorkflowWriteIntent intent, CancellationToken cancellationToken = default) =>
            BeginAsync(cancellationToken);

        private sealed class Joined : ReeveWorkflow.Editor.IWorkflowEditorTransactionScope
        {
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    internal static Reeve.Infrastructure.Automations.WorkflowDraftPublisher DraftPublisherFor(
        ReeveDbContext host,
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks) =>
        new(host.WorkflowStore(), EditorFor(host, blocks), SettlementsFor(host),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Automations.WorkflowDraftPublisher>.Instance);

    private sealed class HostClock(Reeve.Application.Abstractions.ISystemClock clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.UtcNow;
    }

    internal static IWorkflowCatalog CatalogOver(
        ReeveDbContext host, Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks) =>
        new WorkflowCatalog(host.WorkflowStore(), blocks,
            Reeve.Tests.Shared.TestWorkflowCompiler.CompilerOver(host.WorkflowStore(), blocks),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null));

    internal static IServiceCollection AddWorkflowContextOver(this IServiceCollection services, string storeName) =>
        services.AddDbContext<WorkflowDbContext>(options => options
            .UseInMemoryDatabase(storeName)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));

    internal static void ServedBy(IServiceProvider substitute, ReeveDbContext host)
    {
        substitute.GetService(typeof(ReeveDbContext)).Returns(host);
        substitute.GetService(typeof(WorkflowDbContext)).Returns(host.WorkflowStore());

        substitute.GetService(typeof(IWorkflowAuthorization)).Returns(
            _ => new ReeveWorkflowAuthorization((IAuthorizationService)substitute.GetService(typeof(IAuthorizationService))!));
        substitute.GetService(typeof(IWorkflowAuditSink)).Returns(
            _ => new ReeveWorkflowAuditSink(
                (IAuditWriter)substitute.GetService(typeof(IAuditWriter))!,
                NullLogger<ReeveWorkflowAuditSink>.Instance));
    }
}
