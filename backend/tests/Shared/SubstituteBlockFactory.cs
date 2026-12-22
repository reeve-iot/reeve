using NSubstitute;
using ReeveWorkflow.Abstractions;

namespace Reeve.Tests.Shared;

internal static class SubstituteBlockFactory
{
    public static IWorkflowBlockFactory Create()
    {
        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.WaitBoundFrom.Returns((string?)null);
        return factory;
    }
}
