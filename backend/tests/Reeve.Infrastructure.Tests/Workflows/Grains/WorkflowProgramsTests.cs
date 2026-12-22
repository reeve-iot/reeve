#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowProgramsTests
{
    [Fact]
    public void A_version_without_a_program_makes_no_callee()
    {
        var workflow = new Workflow(Guid.NewGuid(), "broken", null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        var compiled = new CompiledWorkflowVersion(Verdict(Guid.NewGuid()), null);

        var callee = () => WorkflowPrograms.CalleeOf(workflow, compiled);

        callee.Should().Throw<InvalidOperationException>().WithMessage($"*{workflow.Id}*has no program*");
    }

    private static CompilationVerdict Verdict(Guid versionId) =>
        new(versionId, "digest", "dependencies", false, [], [], "compiler", DateTimeOffset.UnixEpoch);
}
