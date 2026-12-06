using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthStepHandlerTests
{
    private static OAuthStepHandler BuildHandler(PluginOAuthOptions? opts = null, Action<RedisValue>? onStateStored = null,
        Action<IDatabase>? onDatabaseCreated = null)
    {
        var options = Options.Create(opts ?? new PluginOAuthOptions());
        var redis = Substitute.For<IConnectionMultiplexer>();
        var db = Substitute.For<IDatabase>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(call =>
            {
                onStateStored?.Invoke(call.ArgAt<RedisValue>(1));
                return Task.FromResult(true);
            });
        db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(), Arg.Any<When>(), Arg.Any<CommandFlags>())
            .Returns(call =>
            {
                onStateStored?.Invoke(call.ArgAt<RedisValue>(1));
                return Task.FromResult(true);
            });
        onDatabaseCreated?.Invoke(db);
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var logger = LoggerFactory.Create(_ => { }).CreateLogger<OAuthStepHandler>();
        return new OAuthStepHandler(redis, options, auditWriter, logger,
            PluginOAuthEgressTests.Egress(_ => []));
    }

    private static OAuth2StepDefinition MakeDefinition(bool pkce = true, string? authEndpoint = null, string? tokenEndpoint = null) =>
        new(
            AuthorizationEndpoint: new Uri(authEndpoint ?? "https://provider.example.com/authorize"),
            TokenEndpoint: new Uri(tokenEndpoint ?? "https://provider.example.com/token"),
            ClientId: "test-client",
            ClientSecret: "test-secret",
            Scopes: ["read", "write"],
            Pkce: pkce);

    [Fact]
    public async Task Authorization_state_receives_the_resolved_client_secret_literal()
    {
        IDatabase? database = null;
        var handler = BuildHandler(onDatabaseCreated: value => database = value);

        await handler.BuildAuthorizationUrlAsync(
            MakeDefinition() with { ClientSecret = "resolved-client-secret-value" },
            new OAuthStateBindingInput
            {
                FlowId = "flow",
                StepId = "oauth",
                PluginTypeId = "spotify",
                UserId = Guid.NewGuid(),
                RedirectUri = "https://home.example/api/plugins/oauth/callback",
                GrantedHosts = ["provider.example.com"],
            }, CancellationToken.None);

        var serializedState = database!.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync))
            .Select(call => call.GetArguments()[1]?.ToString())
            .First(value => value?.Contains("flowId", StringComparison.Ordinal) == true);
        serializedState.Should().Contain("resolved-client-secret-value");
    }

    [Fact]
    public async Task The_consumed_state_carries_the_hosts_the_authorization_url_was_built_under()
    {
        IDatabase? database = null;
        var handler = BuildHandler(onDatabaseCreated: value => database = value);
        await handler.BuildAuthorizationUrlAsync(MakeDefinition(), new OAuthStateBindingInput
        {
            FlowId = "flow",
            StepId = "oauth",
            PluginTypeId = "spotify",
            UserId = Guid.NewGuid(),
            RedirectUri = "https://home.example/api/plugins/oauth/callback",
            GrantedHosts = ["provider.example.com", "api.example.com"],
        }, CancellationToken.None);
        var stored = (RedisValue)database!.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync))
            .Select(call => call.GetArguments()[1])
            .First()!;
        database!.StringGetDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(stored);

        var record = await handler.ConsumeStateAsync("state", CancellationToken.None);

        record!.GrantedHosts.Should().Equal("provider.example.com", "api.example.com");
    }

    [Theory]
    [InlineData("provider.example.com", false)]
    [InlineData("other.example.com", true)]
    public async Task An_authorization_url_is_refused_when_the_token_endpoint_is_outside_the_plugin_grant(string granted, bool refused)
    {
        IDatabase? database = null;
        var handler = BuildHandler(onDatabaseCreated: value => database = value);

        var build = () => handler.BuildAuthorizationUrlAsync(MakeDefinition(), new OAuthStateBindingInput
        {
            FlowId = "flow",
            StepId = "oauth",
            PluginTypeId = "spotify",
            UserId = Guid.NewGuid(),
            RedirectUri = "https://home.example/api/plugins/oauth/callback",
            GrantedHosts = [granted],
        }, CancellationToken.None);

        if (refused)
            (await build.Should().ThrowAsync<PluginOAuthDefinitionRejectedException>())
                .Which.Reason.Should().Be(PluginOAuthDefinitionRejectedException.TokenEndpointNotGranted);
        else
            await build.Should().NotThrowAsync();
        database!.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync))
            .Should().Be(!refused);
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
