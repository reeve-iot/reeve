using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowOwnerDeviceViewLookupFailureTests
{
    [Fact]
    public async Task A_lookup_that_throws_answers_unknown_to_every_fire_waiting_on_it_and_to_the_next_batch()
    {
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var view = new WorkflowOwnerDeviceView(scopes, NullLogger<WorkflowOwnerDeviceView>.Instance);

        var first = await Task.WhenAll(
            view.OwnerMayViewAsync(Guid.NewGuid(), Guid.NewGuid()),
            view.OwnerMayViewAsync(Guid.NewGuid(), Guid.NewGuid())).WaitAsync(TimeSpan.FromSeconds(30));
        var next = await view.OwnerMayViewAsync(Guid.NewGuid(), Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(30));

        first.Should().AllBeEquivalentTo(OwnerDeviceAnswer.Unknown, "a failed lookup is neither a grant nor a refusal");
        next.Should().Be(OwnerDeviceAnswer.Unknown, "the drain survives a failed batch and answers the next one");
    }
}
