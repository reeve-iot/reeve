using AwesomeAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthStepHandlerTests
{
    private readonly InMemoryOneTimeTokens tokens = new();

    private OAuthStepHandler BuildHandler(PluginOAuthOptions? opts = null) =>
        new(tokens, Options.Create(opts ?? new PluginOAuthOptions()), Substitute.For<IAuditWriter>(),
            NullLogger<OAuthStepHandler>.Instance, PluginOAuthEgressTests.Egress(_ => []));

    private static OAuthStateBindingInput MakeBinding(params string[] grantedHosts) => new()
    {
        FlowId = "flow",
        StepId = "oauth",
        PluginTypeId = "spotify",
        UserId = Guid.NewGuid(),
        RedirectUri = "https://home.example/api/plugins/oauth/callback",
        GrantedHosts = grantedHosts,
    };

    private static string StateOf(string authorizationUrl) =>
        QueryHelpers.ParseQuery(new Uri(authorizationUrl).Query)["state"].ToString();

    private static OAuth2StepDefinition MakeDefinition(bool pkce = true, string? authEndpoint = null, string? tokenEndpoint = null) =>
        new(
            AuthorizationEndpoint: new Uri(authEndpoint ?? "https://provider.example.com/authorize"),
            TokenEndpoint: new Uri(tokenEndpoint ?? "https://provider.example.com/token"),
            ClientId: "test-client",
            ClientSecret: "test-secret",
            Scopes: ["read", "write"],
            Pkce: pkce);

    [Fact]
    public async Task A_state_saved_by_one_handler_is_consumed_once_by_another()
    {
        var url = await BuildHandler().BuildAuthorizationUrlAsync(
            MakeDefinition() with { ClientSecret = "resolved-client-secret-value" },
            MakeBinding("provider.example.com", "api.example.com"), CancellationToken.None);
        var other = BuildHandler();

        var record = await other.ConsumeStateAsync(StateOf(url), CancellationToken.None);

        record!.ClientSecret.Should().Be("resolved-client-secret-value");
        record.CodeVerifier.Should().NotBeNullOrEmpty();
        record.GrantedHosts.Should().Equal("provider.example.com", "api.example.com");
        (await other.ConsumeStateAsync(StateOf(url), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Peeking_at_a_state_leaves_it_for_the_callback_that_consumes_it()
    {
        var handler = BuildHandler();
        var state = StateOf(await handler.BuildAuthorizationUrlAsync(MakeDefinition(), MakeBinding("provider.example.com"), CancellationToken.None));

        (await handler.PeekStateAsync(state, CancellationToken.None))!.FlowId.Should().Be("flow");

        (await handler.ConsumeStateAsync(state, CancellationToken.None))!.FlowId.Should().Be("flow");
    }

    [Fact]
    public async Task Parked_tokens_are_handed_out_once_and_only_to_their_own_step()
    {
        var parked = new PendingOAuthTokens("access", "refresh", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "read");
        await BuildHandler().SavePendingTokensAsync("flow", "oauth", parked, CancellationToken.None);
        var other = BuildHandler();

        (await other.HasPendingTokensAsync("flow", "another-step", CancellationToken.None)).Should().BeFalse();
        (await other.HasPendingTokensAsync("flow", "oauth", CancellationToken.None)).Should().BeTrue();
        (await other.ConsumePendingTokensAsync("flow", "oauth", CancellationToken.None)).Should().Be(parked);
        (await other.ConsumePendingTokensAsync("flow", "oauth", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task State_and_parked_tokens_live_for_the_configured_lifetime()
    {
        var handler = BuildHandler(new PluginOAuthOptions { StateTtlSeconds = 120 });

        await handler.BuildAuthorizationUrlAsync(MakeDefinition(), MakeBinding("provider.example.com"), CancellationToken.None);
        await handler.SavePendingTokensAsync("flow", "oauth", new PendingOAuthTokens("access", null, default, "read"), CancellationToken.None);

        tokens.Lifetimes.Should().Equal(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(120));
    }

    [Theory]
    [InlineData("provider.example.com", false)]
    [InlineData("other.example.com", true)]
    public async Task An_authorization_url_is_refused_when_the_token_endpoint_is_outside_the_plugin_grant(string granted, bool refused)
    {
        var handler = BuildHandler();

        var build = () => handler.BuildAuthorizationUrlAsync(MakeDefinition(), MakeBinding(granted), CancellationToken.None);

        if (refused)
            (await build.Should().ThrowAsync<PluginOAuthDefinitionRejectedException>())
                .Which.Reason.Should().Be(PluginOAuthDefinitionRejectedException.TokenEndpointNotGranted);
        else
            await build.Should().NotThrowAsync();
        tokens.Lifetimes.Should().HaveCount(refused ? 0 : 1);
    }

    [Fact]
    public void GenerateState_produces_1000_unique_values()
    {
        var states = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 1000; i++)
        {
            var s = OAuthStepHandler.GenerateState();
            states.Should().NotContain(s, because: $"duplicate found at iteration {i}");
            states.Add(s);
        }
        states.Should().HaveCount(1000);
    }

    [Fact]
    public void GenerateState_is_url_safe_base64()
    {
        for (var i = 0; i < 50; i++)
        {
            var s = OAuthStepHandler.GenerateState();
            s.Should().MatchRegex("^[A-Za-z0-9\\-_]+$",
                because: "state must be URL-safe base64 (no +, /, or =)");
        }
    }

    [Fact]
    public void DeriveCodeChallenge_matches_rfc7636_appendix_b_test_vector()
    {
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string expectedChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        var challenge = OAuthStepHandler.DeriveCodeChallenge(verifier);

        challenge.Should().Be(expectedChallenge, because: "RFC 7636 Appendix B test vector must match exactly");
    }

    [Fact]
    public void DeriveCodeChallenge_output_is_url_safe_base64_without_padding()
    {
        var verifier = OAuthStepHandler.GenerateCodeVerifier();
        var challenge = OAuthStepHandler.DeriveCodeChallenge(verifier);
        challenge.Should().MatchRegex("^[A-Za-z0-9\\-_]+$");
        challenge.Should().NotContain("=", because: "padding must be stripped");
    }

    [Fact]
    public void ValidateDefinition_rejects_http_token_endpoint()
    {
        var handler = BuildHandler();
        var definition = MakeDefinition(tokenEndpoint: "http://provider.example.com/token");

        var error = handler.ValidateDefinition(definition, "test-plugin");

        error.Should().Be("oauth_endpoint_must_be_https",
            because: "http:// TokenEndpoint must be rejected at validation time");
    }

    [Fact]
    public void ValidateDefinition_rejects_http_authorization_endpoint()
    {
        var handler = BuildHandler();
        var definition = MakeDefinition(authEndpoint: "http://provider.example.com/authorize");

        var error = handler.ValidateDefinition(definition, "test-plugin");

        error.Should().Be("oauth_endpoint_must_be_https",
            because: "http:// AuthorizationEndpoint must be rejected at validation time");
    }

    [Fact]
    public void ValidateDefinition_accepts_https_endpoints()
    {
        var handler = BuildHandler();
        var definition = MakeDefinition();

        var error = handler.ValidateDefinition(definition, "test-plugin");

        error.Should().BeNull(because: "valid https endpoints should pass validation");
    }

    [Fact]
    public void ValidateDefinition_rejects_non_pkce_when_plugin_type_not_allowed()
    {
        var handler = BuildHandler(new PluginOAuthOptions
        {
            AllowNonPkcePluginTypes = [],
        });
        var definition = MakeDefinition(pkce: false);

        var error = handler.ValidateDefinition(definition, "unlisted-plugin-type");

        error.Should().Be("non_pkce_disabled",
            because: "non-PKCE plugin must be rejected if its type id is not in AllowNonPkcePluginTypes");
    }

    [Fact]
    public void ValidateDefinition_allows_non_pkce_when_plugin_type_is_explicitly_allowed()
    {
        const string pluginTypeId = "plain-provider-plugin";
        var handler = BuildHandler(new PluginOAuthOptions
        {
            AllowNonPkcePluginTypes = [pluginTypeId],
        });
        var definition = MakeDefinition(pkce: false);

        var error = handler.ValidateDefinition(definition, pluginTypeId);

        error.Should().BeNull(because: "explicitly allowed non-PKCE plugin type should pass");
    }

    [Fact]
    public void ValidateDefinition_rejects_non_pkce_when_different_type_id_in_allowlist()
    {
        var handler = BuildHandler(new PluginOAuthOptions
        {
            AllowNonPkcePluginTypes = ["other-plugin"],
        });
        var definition = MakeDefinition(pkce: false);

        var error = handler.ValidateDefinition(definition, "unlisted-plugin-type");

        error.Should().Be("non_pkce_disabled",
            because: "only the exact matching type id should be allowed");
    }

    [Fact]
    public void UrlSafeBase64_strips_padding_and_uses_url_safe_chars()
    {
        byte[] input = [0xFB, 0xFF, 0xFE];
        var result = OAuthStepHandler.UrlSafeBase64(input);
        result.Should().NotContain("+");
        result.Should().NotContain("/");
        result.Should().NotContain("=");
        result.Should().MatchRegex("^[A-Za-z0-9\\-_]+$");
    }
}
