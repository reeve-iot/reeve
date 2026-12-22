using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBlockRegistryPrivilegedTests
{
    private readonly WorkflowBlockRegistry registry = new([], [], scriptingOn: true);

    [Fact]
    public void A_script_block_that_is_not_registered_counts_as_privileged()
    {
        var contains = registry.ContainsPrivilegedBlock(
            new HashSet<string> { "unknown", WorkflowScriptingSwitch.ScriptBlockTypeId });

        contains.Should().BeTrue();
    }

    [Fact]
    public void An_unregistered_block_that_is_no_script_does_not_count_as_privileged()
    {
        var contains = registry.ContainsPrivilegedBlock(new HashSet<string> { "unknown" });

        contains.Should().BeFalse();
    }
}
