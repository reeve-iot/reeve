using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using Reeve.Application.Telemetry;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDebugSessionOutcomeParityTests
{
    private static Dictionary<string, string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);

    [Fact]
    public void The_library_and_Reeve_name_the_same_outcomes_with_the_same_values()
    {
        var library = Constants(typeof(WorkflowDebugSessionOutcomes));
        var host = Constants(typeof(DomainMetrics.WorkflowDebugSessionOutcomeLabel));

        library.Should().BeEquivalentTo(host);
    }
}
