using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.OAuth;

[Collection("InfrastructureIntegration")]
public sealed class PluginOAuthRefreshTests : IAsyncLifetime
{
    private const string Renewed = """{"access_token":"access-2","refresh_token":"refresh-2","expires_in":3600}""";
    private const string InvalidGrant = """{"error":"invalid_grant","error_description":"refresh-1 was revoked"}""";

    private PluginSignInRig rig = null!;

    public async ValueTask InitializeAsync() => rig = await PluginSignInRig.CreateAsync();

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public async Task A_token_with_more_than_five_minutes_left_is_returned_without_a_request()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromSeconds(301));

        var token = await rig.TokenForThePluginAsync();

        token!.AccessToken.Should().Be("access-1");
        rig.Provider.Requests.Should().Be(0);
    }

    [Fact]
    public async Task An_expired_token_is_refreshed_when_the_plugin_asks_and_the_rotated_refresh_token_is_stored()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromHours(-2));
        rig.Provider.Answers(HttpStatusCode.OK, Renewed);

        var token = await rig.TokenForThePluginAsync();

        token!.AccessToken.Should().Be("access-2");
        token.RefreshToken.Should().Be("refresh-2");
        token.ExpiresAt.Should().Be(rig.Time.GetUtcNow().AddHours(1));
        token.ScopeSpaceSeparated.Should().Be("scope");
        rig.Provider.LastForm.Should().Contain("grant_type=refresh_token").And.Contain("refresh_token=refresh-1").And.Contain("client_id=client-id");
        rig.Audit.Actions.Should().BeEmpty("a routine refresh is no event");
    }

    [Fact]
    public async Task A_provider_that_sends_no_new_refresh_token_keeps_the_old_one()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(1));
        rig.Provider.Answers(HttpStatusCode.OK, """{"access_token":"access-2","expires_in":"3600"}""");

        var token = await rig.TokenForThePluginAsync();

        token!.AccessToken.Should().Be("access-2");
        token.RefreshToken.Should().Be("refresh-1");
    }

    [Fact]
    public async Task A_provider_that_is_down_for_an_hour_raises_no_flag_and_no_alert_and_the_next_answer_heals()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(4));

        for (var minute = 0; minute < 60; minute++)
        {
            (await rig.EnsureFreshAsync()).Should().Be(new OAuthFreshness.ProviderUnreachable());
            rig.Time.Advance(TimeSpan.FromMinutes(1));
        }

        (await rig.RequiresReauthAsync()).Should().BeFalse();
        rig.Issues.Open.Should().BeFalse();
        rig.Audit.Actions.Should().BeEmpty();
        rig.Provider.Answers(HttpStatusCode.OK, Renewed);
        (await rig.TokenForThePluginAsync())!.AccessToken.Should().Be("access-2");
    }

    [Fact]
    public async Task A_token_that_is_still_valid_is_returned_while_the_provider_is_down_and_a_clear_error_once_it_expired()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(4));

        var whileValid = await rig.TokenForThePluginAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        var expired = () => rig.TokenForThePluginAsync();

        whileValid!.AccessToken.Should().Be("access-1");
        (await expired.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("The provider cannot be reached*");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_busy_or_broken_provider_counts_as_unreachable(HttpStatusCode status)
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answers(status, """{"error":"invalid_grant"}""");

        (await rig.EnsureFreshAsync()).Should().Be(new OAuthFreshness.ProviderUnreachable());
        (await rig.RequiresReauthAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_request_that_times_out_counts_as_unreachable()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answer = () => throw new TaskCanceledException("the request timed out");

        (await rig.EnsureFreshAsync()).Should().Be(new OAuthFreshness.ProviderUnreachable());
    }

    [Fact]
    public async Task Invalid_grant_clears_the_refresh_token_flags_the_instance_and_raises_the_alert_once()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answers(HttpStatusCode.BadRequest, InvalidGrant);

        var plugin = () => rig.TokenForThePluginAsync();

        (await plugin.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("Sign in again in the plugin's settings*");
        (await plugin.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("Sign in again in the plugin's settings*");
        (await rig.StoredAsync())!.RefreshToken.Should().BeNull();
        (await rig.RequiresReauthAsync()).Should().BeTrue();
        rig.Issues.Open.Should().BeTrue();
        rig.Audit.Actions.Should().Equal("plugin.oauth.reauth_required");
        rig.Provider.Requests.Should().Be(1);
    }

    [Fact]
    public async Task An_alert_that_could_not_be_raised_is_raised_by_the_next_attempt()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answers(HttpStatusCode.BadRequest, InvalidGrant);
        rig.Issues.FailNext = true;

        await rig.EnsureFreshAsync();
        var afterTheFailure = rig.Issues.Open;
        await rig.EnsureFreshAsync();

        afterTheFailure.Should().BeFalse();
        rig.Issues.Open.Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""", "invalid_client")]
    [InlineData(HttpStatusCode.OK, """{"error":"bad_refresh_token"}""", "bad_refresh_token")]
    [InlineData(HttpStatusCode.NotFound, "<html>gone</html>", "HTTP 404 without a usable answer")]
    public async Task Any_other_answer_is_a_refusal_that_names_the_provider_s_error_and_flags_nothing(HttpStatusCode status, string body, string reason)
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answers(status, body);
        var plugin = () => rig.TokenForThePluginAsync();

        (await rig.EnsureFreshAsync()).Should().Be(new OAuthFreshness.Refused(reason));
        (await plugin.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage($"The provider refused*{reason}");
        (await rig.RequiresReauthAsync()).Should().BeFalse();
        rig.Issues.Open.Should().BeFalse();
        (await rig.StoredAsync())!.RefreshToken.Should().Be("refresh-1");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, Renewed)]
    [InlineData(HttpStatusCode.BadRequest, InvalidGrant)]
    public async Task A_person_who_signs_in_while_a_refresh_is_running_keeps_the_new_sign_in(HttpStatusCode status, string body)
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answer = async () =>
        {
            await rig.SignInAgainAsync("access-new", "refresh-new", TimeSpan.FromHours(1));
            return ScriptedTokenEndpoint.Json(status, body);
        };

        var token = await rig.TokenForThePluginAsync();

        token!.AccessToken.Should().Be("access-new");
        token.RefreshToken.Should().Be("refresh-new");
        (await rig.RequiresReauthAsync()).Should().BeFalse();
        rig.Issues.Open.Should().BeFalse();
    }

    [Fact]
    public async Task A_row_that_cannot_be_decrypted_asks_for_a_new_sign_in_and_is_kept_and_a_new_sign_in_clears_the_flag()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromHours(1));
        await rig.MakeUnreadableAsync();
        var plugin = () => rig.TokenForThePluginAsync();

        (await plugin.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("Sign in again in the plugin's settings*");

        (await rig.RowAsync()).RefreshTokenEncrypted.Should().NotBeNull();
        (await rig.RequiresReauthAsync()).Should().BeTrue();
        rig.Issues.Open.Should().BeTrue();
        rig.Provider.Requests.Should().Be(0);
        await rig.SignInAgainAsync("access-new", "refresh-new", TimeSpan.FromHours(1));
        (await plugin())!.AccessToken.Should().Be("access-new");
        (await rig.RequiresReauthAsync()).Should().BeFalse();
        rig.Issues.Open.Should().BeFalse();
    }

    [Fact]
    public async Task A_refresh_that_works_clears_a_flag_an_earlier_failure_left()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        await rig.MakeUnreadableAsync();
        await rig.EnsureFreshAsync();
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answers(HttpStatusCode.OK, Renewed);

        await rig.EnsureFreshAsync();

        (await rig.RequiresReauthAsync()).Should().BeFalse();
        rig.Issues.Open.Should().BeFalse();
        rig.Audit.Actions.Should().Equal("plugin.oauth.reauth_required", "plugin.oauth.reauth_cleared");
    }

    [Fact]
    public async Task A_sign_in_without_a_refresh_token_raises_the_alert_only_when_it_runs_out_and_never_flags_the_instance()
    {
        await rig.SignInAsync("access-1", null, TimeSpan.FromHours(1));

        var early = await rig.EnsureFreshAsync(force: true);
        var alertEarly = rig.Issues.Open;
        rig.Time.Advance(TimeSpan.FromHours(1));
        var late = await rig.EnsureFreshAsync();

        early.Should().Be(new OAuthFreshness.Fresh());
        alertEarly.Should().BeFalse();
        late.Should().Be(new OAuthFreshness.SignInRequired());
        rig.Issues.Open.Should().BeTrue();
        (await rig.RequiresReauthAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_forced_refresh_asks_the_provider_although_the_token_is_still_fresh()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromHours(10));
        rig.Provider.Answers(HttpStatusCode.OK, Renewed);

        await rig.EnsureFreshAsync();
        var unforced = rig.Provider.Requests;
        await rig.EnsureFreshAsync(force: true);

        unforced.Should().Be(0);
        rig.Provider.Requests.Should().Be(1);
        (await rig.StoredAsync())!.RefreshToken.Should().Be("refresh-2");
    }

    [Fact]
    public async Task An_instance_that_is_not_running_sends_nothing_and_its_valid_token_is_still_returned()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(4));
        rig.Context = null;

        var freshness = await rig.EnsureFreshAsync();
        var whileValid = await rig.TokenForThePluginAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        var expired = () => rig.TokenForThePluginAsync();

        freshness.Should().Be(new OAuthFreshness.InstanceNotRunning());
        whileValid!.AccessToken.Should().Be("access-1");
        (await expired.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*the plugin instance is not running*");
        rig.Provider.Requests.Should().Be(0);
    }

    [Fact]
    public async Task A_stop_before_the_request_sends_nothing_and_a_stop_after_it_still_saves_the_rotated_token()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        using var stopping = new CancellationTokenSource();
        rig.Provider.Answer = async () =>
        {
            await stopping.CancelAsync();
            return ScriptedTokenEndpoint.Json(HttpStatusCode.OK, Renewed);
        };

        var refused = () => rig.EnsureFreshAsync(stopping: stopped.Token);
        await refused.Should().ThrowAsync<OperationCanceledException>();
        var sentWhileStopped = rig.Provider.Requests;
        await rig.EnsureFreshAsync(stopping: stopping.Token);

        sentWhileStopped.Should().Be(0);
        (await rig.StoredAsync())!.RefreshToken.Should().Be("refresh-2");
    }
}
