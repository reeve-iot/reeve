using NSubstitute;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

internal sealed class StartScope
{
    private readonly Dictionary<Guid, Workflow> workflows = [];

    public StartScope()
    {
        Scope.Store.Returns(Store);
        Scope.Journal.Returns(Journal);
        Scope.Audit.Returns(Audit);
        Scope.Authorization.Returns(Authorization);
        Store.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => workflows.GetValueOrDefault(call.Arg<Guid>()));
        Authorization.MayReferenceWorkflowAsync(Arg.Any<Guid>(), Arg.Any<Workflow>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Workflow>().CreatedByUserId == call.Arg<Guid>());
    }

    public IWorkflowRunScope Scope { get; } = Substitute.For<IWorkflowRunScope>();

    public IWorkflowStore Store { get; } = Substitute.For<IWorkflowStore>();

    public IWorkflowRunJournal Journal { get; } = Substitute.For<IWorkflowRunJournal>();

    public IWorkflowAuditSink Audit { get; } = Substitute.For<IWorkflowAuditSink>();

    public IWorkflowAuthorization Authorization { get; } = Substitute.For<IWorkflowAuthorization>();

    public Workflow Add(Guid owner, params Guid[] calls)
    {
        var workflow = Unpublished(owner);
        workflow.SetCurrentVersion(VersionOf(workflow, calls), DateTimeOffset.UnixEpoch);
        return workflow;
    }

    public Workflow Unpublished(Guid owner)
    {
        var workflow = new Workflow(Guid.NewGuid(), "workflow", null, owner, DateTimeOffset.UnixEpoch);
        workflows[workflow.Id] = workflow;
        return workflow;
    }

    public static WorkflowVersion VersionOf(Workflow workflow, params Guid[] calls)
    {
        var steps = calls
            .Select((callee, index) => new GraphStep($"call{index}", "SubWorkflow")
            {
                Config = new Dictionary<string, object?> { ["WorkflowId"] = callee.ToString() },
            })
            .ToArray();
        return new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, MachineGraphs.Chain(steps).ToJson(), null, null,
            workflow.CreatedByUserId, DateTimeOffset.UnixEpoch);
    }
}
