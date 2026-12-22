using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.OAuth;

[Collection("InfrastructureIntegration")]
public sealed class IdleSignInsStepTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly List<string> asked = [];
    private ReeveDbContext db = null!;

    public async ValueTask InitializeAsync() => db = await TestDbContextFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await db.DisposeAsync();

    [Fact]
    public async Task An_idle_sign_in_is_renewed_once_and_the_others_are_left_alone()
    {
        AddPlugin("Idle", TimeSpan.FromDays(8), Renews);
        AddPlugin("Fresh", TimeSpan.FromDays(6), Renews);
        AddPlugin("Switched off", TimeSpan.FromDays(8), Renews, enabled: false);
        AddPlugin("No refresh token", TimeSpan.FromDays(8), Renews, refreshToken: null);
        await db.SaveChangesAsync();

        var first = await RunAsync();
        var second = await RunAsync();

        asked.Should().Equal("Idle");
        first.Should().BeOfType<StepOutcome.Done>().Which.Detail.Should().Contain("1 renewed");
        second.Should().Be(new StepOutcome.Done());
    }

    [Fact]
    public async Task A_provider_that_cannot_be_reached_and_a_sign_in_that_ended_do_not_fail_the_step()
    {
        AddPlugin("Unreachable", TimeSpan.FromDays(11), Answers(new OAuthFreshness.ProviderUnreachable()));
        AddPlugin("Ended", TimeSpan.FromDays(10), Answers(new OAuthFreshness.SignInRequired()));
        AddPlugin("Stopped", TimeSpan.FromDays(9), Answers(new OAuthFreshness.InstanceNotRunning()));
        AddPlugin("Idle", TimeSpan.FromDays(8), Renews);
        await db.SaveChangesAsync();

        var outcome = await RunAsync();

        asked.Should().Equal("Unreachable", "Ended", "Stopped", "Idle");
        outcome.Should().BeOfType<StepOutcome.Done>().Which.Detail.Should()
            .Contain("1 renewed").And.Contain("1 with an unreachable provider")
            .And.Contain("1 in need of a new sign-in").And.Contain("1 of a plugin that is not running");
    }

    [Fact]
    public async Task A_failure_and_a_refusal_are_named_after_the_other_sign_ins_were_renewed()
    {
        AddPlugin("Broken", TimeSpan.FromDays(10), _ => throw new InvalidOperationException("the database is away"));
        AddPlugin("Refused", TimeSpan.FromDays(9), Answers(new OAuthFreshness.Refused("invalid_client")));
        AddPlugin("Idle", TimeSpan.FromDays(8), Renews);
        await db.SaveChangesAsync();

        var run = RunAsync;

        (await run.Should().ThrowAsync<AggregateException>()).Which.Message.Should()
            .Contain("Broken").And.Contain("the database is away")
            .And.Contain("Refused").And.Contain("invalid_client")
            .And.NotContain("Idle").And.NotContain("encrypted");
        asked.Should().Equal("Broken", "Refused", "Idle");
    }

    private Task<StepOutcome> RunAsync() =>
        new IdleSignInsStep(db, cluster, new FakeTimeProvider(Now)).RunAsync(CancellationToken.None);

    private void AddPlugin(
        string name, TimeSpan idleFor, Func<Guid, Task<OAuthFreshness>> answer, bool enabled = true, string? refreshToken = "encrypted-refresh")
    {
        var id = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(id, PluginSignInRig.PluginTypeId, name, enabled, Now));
        db.OAuthClientTokens.Add(new OAuthClientTokenRecord(
            id, "encrypted-access", refreshToken, Now - idleFor + TimeSpan.FromHours(1), "scope", Now - idleFor));
        var grain = Substitute.For<IPluginOAuthGrain>();
        grain.EnsureFreshAsync(force: true).Returns(_ =>
        {
            asked.Add(name);
            return answer(id);
        });
        cluster.Grains.GetGrain<IPluginOAuthGrain>(id).Returns(grain);
    }

    private static Func<Guid, Task<OAuthFreshness>> Answers(OAuthFreshness freshness) => _ => Task.FromResult(freshness);

    private async Task<OAuthFreshness> Renews(Guid id)
    {
        await db.OAuthClientTokens.Where(token => token.PluginInstanceId == id)
            .ExecuteUpdateAsync(token => token.SetProperty(entity => entity.UpdatedAtUtc, Now));
        return new OAuthFreshness.Fresh();
    }
}
