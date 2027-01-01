using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BusinessEvents;
using Xunit;

namespace Reeve.Infrastructure.Tests.BusinessEvents;

public sealed class BusinessEventRegistrationTests
{
    private sealed record Happened(int Number);

    private sealed class Handler : IFollow<Happened>
    {
        public Task HandleAsync(Happened happened, IEventContext context, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class UnnamedDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

    [Fact]
    public void A_domain_without_a_stable_name_is_refused()
    {
        var registration = () => new ServiceCollection().AddFollower<UnnamedDomainGrain, Happened, Handler>();

        registration.Should().Throw<InvalidOperationException>().WithMessage("*[GrainType]*");
    }

    [Fact]
    public void An_event_that_was_not_registered_cannot_be_raised()
    {
        var registry = new BusinessEventRegistry([], []);

        var raising = () => registry.Of(typeof(Happened));

        raising.Should().Throw<InvalidOperationException>().WithMessage("*AddBusinessEvent*");
    }
}
