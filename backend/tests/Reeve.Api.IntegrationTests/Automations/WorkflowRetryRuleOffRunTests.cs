using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

public sealed class RetryRuleOffFactory : ReeveApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Workflow:Engine:RetryOnlyIdempotentBlocks", "false");
    }
}

[Collection("IntegrationTests")]
public sealed class WorkflowRetryRuleOffRunTests : IClassFixture<RetryRuleOffFactory>, IDisposable
{
    private readonly RetryRuleOffFactory factory;

    public WorkflowRetryRuleOffRunTests(RetryRuleOffFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    [Fact]
    public async Task A_deployment_that_turned_the_rule_off_retries_that_block()
    {
        var retries = await WorkflowRetryRuleRunTests.RetriesOfAFailingRequestAsync(factory);

        retries.Should().Be(3, "with the rule off a silent node is retried on this failure whatever its block declares, three times after the first");
    }
}
