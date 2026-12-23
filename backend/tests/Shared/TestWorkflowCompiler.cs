using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Tests.Shared;

internal static class TestWorkflowCompiler
{
    public static WorkflowCompilationService CompilerOver(WorkflowDbContext context, IWorkflowBlocks blocks) =>
        new(blocks, new CompilerScopes(new EfWorkflowStore(context)), HostCompilationOptions);

    public static WorkflowCompilationService CompilerOver(IWorkflowBlocks blocks) =>
        new(blocks, CompileOnlyScopes, HostCompilationOptions);

    public static WorkflowCompilationService Compiler(
        IServiceScopeFactory scopeFactory, IWorkflowBlocks blocks, IHelperResolver? helperResolver = null) =>
        new(blocks, new EfWorkflowRunScopeFactory(scopeFactory), HostCompilationOptionsFor(helperResolver));

    private static CompilationOptions HostCompilationOptions { get; } = HostCompilationOptionsFor(null);

    private static CompilationOptions HostCompilationOptionsFor(IHelperResolver? helperResolver) =>
        new()
        {
            NamespaceRegistrations = Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All,
            TypeRegistry = TestTypeRegistry.Create(),
            HelperResolver = helperResolver ?? NullHelperResolver.Instance,
        };

    public static IWorkflowRunScopeFactory CompileOnlyScopes { get; } = new CompilerScopes(new NoWorkflows());

    public static IWorkflowAuthorization NoCapabilities { get; } = new OwnWorkflowsAuthorization(refuseCapabilities: false);

    private sealed class OwnWorkflowsAuthorization(bool refuseCapabilities) : IWorkflowAuthorization
    {
        public Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default) =>
            refuseCapabilities
                ? throw new NotSupportedException($"This scope serves a compile only; nothing here answers capability '{capability}'.")
                : Task.FromResult(false);
    }

    private sealed class CompilerScopes(IWorkflowStore store) : IWorkflowRunScopeFactory
    {
        private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

        public IWorkflowRunScope CreateScope() => new Scope(store);

        private sealed class Scope(IWorkflowStore store) : IWorkflowRunScope
        {
            public IServiceProvider Services => NoServices;

            public IWorkflowStore Store => store;

            public IWorkflowRunJournal Journal => throw Refused(nameof(Journal));

            public IWorkflowAuditSink Audit => throw Refused(nameof(Audit));

            public IWorkflowAuthorization Authorization { get; } = new OwnWorkflowsAuthorization(refuseCapabilities: true);

            public void Dispose()
            {
            }

            private static NotSupportedException Refused(string member) =>
                new($"This scope serves a compile only; nothing here answers {member}.");
        }
    }

    private sealed class NoWorkflows : IWorkflowStore
    {
        public Task<ReeveWorkflow.Core.Model.Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken) =>
            throw Refused();

        public Task<ReeveWorkflow.Core.Model.WorkflowVersion?> LoadVersionAsync(
            Guid versionId, CancellationToken cancellationToken) => throw Refused();

        public Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(
            Guid workflowId, CancellationToken cancellationToken) => throw Refused();

        private static NotSupportedException Refused() =>
            new("This compiler has no workflow store; a definition that calls another workflow needs one.");
    }
}
