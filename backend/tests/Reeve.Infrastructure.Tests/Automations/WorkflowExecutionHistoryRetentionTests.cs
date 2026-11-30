using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowExecutionHistoryRetentionTests
{
    [Fact]
    public void Retention_settings_bind_from_the_Workflow_ExecutionHistory_section()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workflow:ExecutionHistory:RetentionDays"] = "30",
                ["Workflow:ExecutionHistory:DeleteBatchSize"] = "250",
                ["Workflow:ExecutionHistory:MaxDeletesPerSweep"] = "900",
                ["Workflow:ExecutionHistory:SweepIntervalHours"] = "2"
            })
            .Build();

        var services = new ServiceCollection();
        services
            .AddOptions<WorkflowOptions>()
            .Bind(configuration.GetSection(WorkflowOptions.SectionName))
            .ValidateDataAnnotations();

        var bound = services.BuildServiceProvider()
            .GetRequiredService<IOptions<WorkflowOptions>>().Value.ExecutionHistory;

        bound.RetentionDays.Should().Be(30, "an operator override must reach the sweep, not silently fall back");
        bound.DeleteBatchSize.Should().Be(250);
        bound.MaxDeletesPerSweep.Should().Be(900);
        bound.SweepIntervalHours.Should().Be(2);
    }

    [Fact]
    public void Retention_settings_fall_back_to_ninety_days_when_the_section_is_absent()
    {
        var services = new ServiceCollection();
        services
            .AddOptions<WorkflowOptions>()
            .Bind(new ConfigurationBuilder().Build().GetSection(WorkflowOptions.SectionName));

        var bound = services.BuildServiceProvider()
            .GetRequiredService<IOptions<WorkflowOptions>>().Value.ExecutionHistory;

        bound.RetentionDays.Should().Be(90, "an install that configures nothing must still get a bounded history");
    }
}
