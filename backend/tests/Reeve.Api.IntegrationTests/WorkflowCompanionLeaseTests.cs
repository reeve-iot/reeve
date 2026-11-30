using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowCompanionLeaseTests(ReeveApiFactory factory)
{
    [Fact]
    public void A_companion_does_not_outlive_the_lease_that_built_it()
    {
        var seen = new HashSet<Guid>();
        var reuses = 0;

        for (var attempt = 0; attempt < 200 && reuses < 3; attempt++)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var companion = db.WorkflowStore();

            if (!seen.Add(db.ContextId.InstanceId))
            {
                reuses++;
                companion.ChangeTracker.Entries().Should().BeEmpty(
                    "a re-leased context must not be handed the previous lease's tracked entities");
            }

            companion.Attach(new ReeveWorkflow.Core.Model.Workflow(
                Guid.NewGuid(), "lease-probe", null, Guid.NewGuid(), DateTimeOffset.UtcNow));
        }

        reuses.Should().BeGreaterThanOrEqualTo(3, "the pool never re-leased a context, so nothing was measured");
    }
}
