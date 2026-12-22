using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class StepUpProviderApiTests : IDisposable
{
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public StepUpProviderApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    [Fact]
    public async Task An_assertion_for_a_DIFFERENT_account_mints_nothing()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");

        var response = await a.CompleteCallbackAsync(issuer: a.Provider.Issuer, subject: "mallorys-own-subject");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("identity_mismatch");
        a.MintedTokens.Should().BeEmpty();
    }

    [Fact]
    public async Task The_RIGHT_subject_at_the_WRONG_issuer_mints_nothing()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");

        var response = await a.CompleteCallbackAsync(
            issuer: StepUpProviderCeremony.OtherIssuer, subject: a.AliceSubject);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("identity_mismatch");
        a.MintedTokens.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_minted_in_one_session_cannot_be_completed_in_another()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");

        var response = await a.CompleteCallbackAsAsync(
            otherSessionUser: a.MalloryUserId, issuer: a.Provider.Issuer, subject: a.MallorySubject);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("identity_mismatch");
        a.MintedTokens.Should().BeEmpty();
    }

    [Fact]
    public async Task An_assertion_authenticated_BEFORE_the_ceremony_began_mints_nothing()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");
        a.IdpReportsAuthenticationAt(a.Now - TimeSpan.FromHours(1));

        var response = await a.CompleteCallbackAsync(issuer: a.Provider.Issuer, subject: a.AliceSubject);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("expired_challenge");
        a.MintedTokens.Should().BeEmpty("no human authenticated, whatever the assertion says about who");
    }

    [Fact]
    public async Task An_assertion_with_no_authentication_time_mints_nothing()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");
        a.IdpReportsNoAuthenticationTime();

        var response = await a.CompleteCallbackAsync(issuer: a.Provider.Issuer, subject: a.AliceSubject);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("expired_challenge");
        a.MintedTokens.Should().BeEmpty();
    }

    [Fact]
    public async Task An_assertion_authenticated_AFTER_the_ceremony_began_still_mints()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");
        a.IdpReportsAuthenticationAt(a.Now + TimeSpan.FromSeconds(5));

        var response = await a.CompleteCallbackAsync(issuer: a.Provider.Issuer, subject: a.AliceSubject);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "body was {0}", await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<StepUpVerifyResponse>();
        (await a.RedeemAsync(body!.StepUpToken, a.AliceUserId, StepUpPurpose.AddFactor))
            .Should().BeTrue("a human who authenticated after we asked is the case this ceremony is FOR");
    }

    [Fact]
    public async Task A_LOGIN_state_cannot_be_completed_at_the_step_up_callback()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");
        var loginState = await a.MintOrdinaryLoginStateAsync();

        var response = await a.CompleteCallbackWithStateAsync(loginState);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("expired_challenge");
        a.MintedTokens.Should().BeEmpty();
    }

    [Fact]
    public async Task A_STEP_UP_state_cannot_be_completed_at_the_LOGIN_callback()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");

        var response = await a.CompleteLoginCallbackWithStepUpStateAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        a.IssuedSessionCookies.Should().BeEmpty();
    }

    [Fact]
    public async Task The_matching_account_mints_a_token_for_the_purpose_it_was_begun_with()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(
            sessionUser: "alice", purpose: "add_factor");

        var response = await a.CompleteCallbackAsync(issuer: a.Provider.Issuer, subject: a.AliceSubject);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<StepUpVerifyResponse>();
        body!.StepUpToken.Should().NotBeNullOrWhiteSpace();

        (await a.RedeemAsync(body.StepUpToken, a.AliceUserId, StepUpPurpose.AddFactor))
            .Should().BeTrue("the token must be good for the purpose the challenge was opened with");
    }

    [Fact]
    public async Task The_minted_token_is_bound_to_the_purpose_and_no_other_purpose_redeems_it()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(
            sessionUser: "alice", purpose: "create_password");

        var token = await a.CompleteAndReadTokenAsync();

        (await a.PeekAsync(token, a.AliceUserId, StepUpPurpose.AddFactor))
            .Should().BeFalse("a create_password token must not enrol a factor");
        (await a.PeekAsync(token, a.AliceUserId, StepUpPurpose.DisableTwoFactor))
            .Should().BeFalse("nor disable the second factor");

        (await a.PeekAsync(token, a.MalloryUserId, StepUpPurpose.CreatePassword))
            .Should().BeFalse("the token carries the user it was minted for, not just a purpose");

        (await a.RedeemAsync(token, a.AliceUserId, StepUpPurpose.CreatePassword)).Should().BeTrue();
    }

    [Fact]
    public async Task The_minted_token_is_good_for_that_purpose_and_no_other()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(
            sessionUser: "alice", purpose: "create_password");
        var token = await a.CompleteAndReadTokenAsync();

        var misuse = await a.Client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken = token });

        misuse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_account_with_no_usable_provider_is_offered_nothing_and_refused()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");
        await a.MakeEveryProviderUnusableAsync();

        var begin = await a.Client.PostAsJsonAsync(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest("add_factor") { BindingVerifier = a.BindingVerifier });
        var offered = (await begin.Content.ReadFromJsonAsync<StepUpBeginResponse>())!;
        offered.AvailableMethods.Should().NotContain("provider", "the chooser must not offer it");

        var opened = await a.Client.PostAsJsonAsync(
            "/api/users/me/step-up/provider/begin",
            new StepUpProviderBeginRequest(offered.ChallengeToken) { BindingVerifier = a.BindingVerifier });

        opened.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "and the door must not accept it either");
        a.MintedTokens.Should().BeEmpty();
    }

    [Fact]
    public async Task An_account_whose_provider_endpoint_pins_a_prompt_is_offered_the_provider_door()
    {
        using var a = await factory.ArrangeStepUpProviderCeremonyAsync(sessionUser: "alice");
        await a.PinPromptOnEveryProviderEndpointAsync("consent");

        var begin = await a.Client.PostAsJsonAsync(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest("add_factor") { BindingVerifier = a.BindingVerifier });
        var offered = (await begin.Content.ReadFromJsonAsync<StepUpBeginResponse>())!;

        offered.AvailableMethods.Should().Contain("provider");
        offered.NoMethodsReason.Should().BeNull("there is a method, so there is no absence to explain");

        var opened = await a.Client.PostAsJsonAsync(
            "/api/users/me/step-up/provider/begin",
            new StepUpProviderBeginRequest(offered.ChallengeToken) { BindingVerifier = a.BindingVerifier });

        opened.StatusCode.Should().Be(HttpStatusCode.OK,
            "the ceremony must actually open, not merely be advertised; body was {0}",
            await opened.Content.ReadAsStringAsync());

        var payload = (await opened.Content.ReadFromJsonAsync<StepUpProviderBeginResponse>())!;
        QueryParameterCount(payload.AuthorizationUrl, "prompt").Should().Be(1);
        QueryParameter(payload.AuthorizationUrl, "prompt").Should().Be("login");
        QueryParameterCount(payload.AuthorizationUrl, "max_age").Should().Be(1);
        QueryParameter(payload.AuthorizationUrl, "max_age").Should().Be("0");
    }

    private static string? QueryParameter(string url, string name) =>
        QueryPairs(url, name).Select(pair => pair.Value).FirstOrDefault();

    private static int QueryParameterCount(string url, string name) => QueryPairs(url, name).Count();

    private static IEnumerable<(string Name, string Value)> QueryPairs(string url, string name)
    {
        foreach (var pair in new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var pairName = separator < 0 ? pair : pair[..separator];
            if (string.Equals(pairName, name, StringComparison.Ordinal))
            {
                yield return (pairName, separator < 0 ? string.Empty : Uri.UnescapeDataString(pair[(separator + 1)..]));
            }
        }
    }
}
