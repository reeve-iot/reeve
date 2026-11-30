using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowOptionsDefaultsTests
{
    [Fact]
    public void Durable_sleep_parking_defaults_to_thirty_seconds_when_workflow_options_are_bound()
    {
        var services = new ServiceCollection();
        services.AddOptions<WorkflowOptions>()
            .Bind(new ConfigurationBuilder().Build().GetSection(WorkflowOptions.SectionName));

        services.BuildServiceProvider().GetRequiredService<IOptions<WorkflowOptions>>().Value.Engine
            .DurableSleepParkWhenAtLeastSeconds.Should().Be(30);
    }
}
