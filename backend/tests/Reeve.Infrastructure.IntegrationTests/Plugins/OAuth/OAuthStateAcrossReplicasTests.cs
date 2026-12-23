using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.OAuth;

[Collection("InfrastructureIntegration")]
public sealed class OAuthStateAcrossReplicasTests
{
    private const string ClientSecret = "the-client-secret";

    private readonly TestClock clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly string database = $"oauth-state-{Guid.NewGuid():N}";

    [Fact]
    public async Task A_flow_started_on_one_replica_is_called_back_once_on_another()
    {
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await using var other = TestDbContextFactory.Create(database, ensureFresh: false);

        var url = await HandlerOver(db).BuildAuthorizationUrlAsync(
            new OAuth2StepDefinition(new Uri("https://provider.example/authorize"), new Uri("https://provider.example/token"),
                "client", ClientSecret, ["read"]),
            new OAuthStateBindingInput
            {
                FlowId = "flow",
                StepId = "oauth",
                PluginTypeId = "spotify",
                UserId = Guid.NewGuid(),
                RedirectUri = "https://home.example/api/plugins/oauth/callback",
                GrantedHosts = ["provider.example"],
            },
            TestContext.Current.CancellationToken);
        var state = QueryHelpers.ParseQuery(new Uri(url).Query)["state"].ToString();
        var row = await db.OneTimeTokens.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);

        Encoding.UTF8.GetString(row.Payload).Should().NotContain(ClientSecret);
        (await HandlerOver(other).ConsumeStateAsync(state, TestContext.Current.CancellationToken))!.ClientSecret.Should().Be(ClientSecret);
        (await HandlerOver(db).ConsumeStateAsync(state, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    private OAuthStepHandler HandlerOver(ReeveDbContext db)
    {
        var egress = Substitute.For<IPluginOAuthEgress>();
        egress.AdmitsTokenEndpoint(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<Uri>()).Returns(true);
        return new OAuthStepHandler(
            new PostgresOneTimeTokens(db, TestDbContextFactory.DataProtectionProvider, clock),
            Options.Create(new PluginOAuthOptions()), Substitute.For<IAuditWriter>(), NullLogger<OAuthStepHandler>.Instance, egress);
    }
}
