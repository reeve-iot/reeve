using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Tests.Shared;

public static class TestTypeRegistry
{
    public static IWorkflowTypeRegistry Create() => new WorkflowTypeRegistry(ReevePortTypes.All);
}
