using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class PersonalAccessTokenCapabilityTests : IAsyncDisposable
{
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.PersonalAccessTokens);

    private readonly Guid _userId = Guid.NewGuid();
    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    private PersonalAccessTokenService Service(IDeploymentCapabilities capabilities)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        return new PersonalAccessTokenService(
            _dbContext, clock, NullLogger<PersonalAccessTokenService>.Instance,
            Substitute.For<IHubCredentialRevocationNotifier>(), capabilities, AccessViews.Over(_dbContext), new DatabaseUserGrantSource(_dbContext));
    }

    [Fact]
    public async Task Issue_with_request_is_refused_when_the_switch_is_off()
    {
        var act = () => Service(Off).IssueAsync(new PatIssueRequest(_userId, "ci", null));

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("personal-access-tokens");
        (await _dbContext.PersonalAccessTokens.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Issue_with_name_is_refused_when_the_switch_is_off()
    {
        var act = () => Service(Off).IssueAsync(_userId, "ci", null);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("personal-access-tokens");
        (await _dbContext.PersonalAccessTokens.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Issue_succeeds_when_the_switch_is_on()
    {
        var issued = await Service(DeploymentCapabilities.All).IssueAsync(new PatIssueRequest(_userId, "ci", null));

        issued.RawToken.Should().StartWith("pat_");
        (await _dbContext.PersonalAccessTokens.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task System_caller_issues_while_the_switch_is_off()
    {
        var issued = await Service(Off).IssueAsync(new PatIssueRequest(_userId, "seed", null), caller: CapabilityCaller.System);

        issued.RawToken.Should().StartWith("pat_");
        (await _dbContext.PersonalAccessTokens.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Listing_and_revoking_stay_open_when_the_switch_is_off()
    {
        var issued = await Service(DeploymentCapabilities.All).IssueAsync(new PatIssueRequest(_userId, "ci", null));
        var service = Service(Off);

        (await service.ListForUserAsync(_userId)).Should().ContainSingle();
        (await service.RevokeAsync(_userId, issued.Token.Id, new PatAudit(_userId, "auth.pat.revoked"))).Should().BeTrue();
    }
}
