using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class AuthApiClientTests
{
    private const string BaseUrl = "https://home.example.com";
    private const string ChallengeToken = "challenge-token-abc123";

    private const string BindingVerifier = "vE7nQ2sT9xK4mB1pL6wZ0aY8cR3hJ5dN7fG2uS4iO6k";

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, bool HasAuthorizationHeader)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, body, request.Headers.Authorization is not null));
            return responder(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task VerifyTwoFactorAsync_posts_the_challenge_and_the_code_to_the_anonymous_verify_route()
    {
        const string responseBody = """
            {
              "requiresPasswordChange": false,
              "requires2Fa": false,
              "challengeToken": null,
              "user": {
                "id": "11111111-1111-1111-1111-111111111111",
                "userName": "alex",
                "displayName": "Alex",
                "email": "alex@example.com",
                "mustChangePassword": false,
                "roles": ["Member"],
                "permissions": ["devices.view"]
              },
              "availableMethods": null
            }
            """;
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var response = await client.VerifyTwoFactorAsync(
            BaseUrl,
            new TotpLoginVerifyRequest(ChallengeToken, Totp: "123456") { BindingVerifier = BindingVerifier });

        response.User!.UserName.Should().Be("alex");
        response.Requires2Fa.Should().BeFalse();

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be("/api/auth/2fa/verify");
        call.Body.Should().Contain($"\"challengeToken\":\"{ChallengeToken}\"");
        call.Body.Should().Contain("\"totp\":\"123456\"");
        call.Body.Should().Contain(
            $"\"bindingVerifier\":\"{BindingVerifier}\"",
            "the verify endpoint proves possession of the verifier the challenge was minted against "
            + "BEFORE it consumes an attempt, and refuses with 401 challenge_expired when it is absent. The "
            + "camelCase key is what the server binds — a serializer setting that dropped or renamed it would "
            + "401 every mobile second factor while every other assertion in this file stayed green");
        call.HasAuthorizationHeader.Should().BeFalse(
            "the endpoint is [AllowAnonymous] and the challenge token IS the credential — this app never sends a "
            + "bearer header at all, and the session it is about to receive arrives as a cookie");
    }

    [Fact]
    public async Task VerifyTwoFactorAsync_carries_the_servers_expiry_code_out_of_a_401()
    {
        using var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.Unauthorized,
            """{"status":401,"title":"Unauthorized","detail":"challenge_expired"}"""));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var act = () => client.VerifyTwoFactorAsync(BaseUrl, new TotpLoginVerifyRequest(ChallengeToken, Totp: "123456"));

        var exception = (await act.Should().ThrowAsync<ApiException>()).Which;
        exception.StatusCode.Should().Be(401);
        exception.Message.Should().Be(
            "challenge_expired",
            "the challenge screen distinguishes an expired challenge (terminal) from a mistyped code (retryable), "
            + "and both are 401 — only the detail string tells them apart");
    }

    [Fact]
    public async Task VerifyTwoFactorAsync_carries_the_servers_rate_limit_code_out_of_a_429()
    {
        using var handler = new RecordingHandler(_ => Json(
            (HttpStatusCode)429,
            """{"status":429,"title":"Too Many Requests","detail":"rate_limited"}"""));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var act = () => client.VerifyTwoFactorAsync(BaseUrl, new TotpLoginVerifyRequest(ChallengeToken, BackupCode: "ABCDE-FGHIJ"));

        var exception = (await act.Should().ThrowAsync<ApiException>()).Which;
        exception.StatusCode.Should().Be(429);
        exception.Message.Should().Be("rate_limited");
    }

    [Theory]
    [InlineData("wrong_code")]
    [InlineData("unknown_or_used_backup_code")]
    public async Task VerifyTwoFactorAsync_carries_the_other_401_detail_codes_out_verbatim(string detail)
    {
        using var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.Unauthorized,
            $$"""{"status":401,"title":"Unauthorized","detail":"{{detail}}"}"""));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var act = () => client.VerifyTwoFactorAsync(BaseUrl, new TotpLoginVerifyRequest(ChallengeToken, Totp: "000000"));

        var exception = (await act.Should().ThrowAsync<ApiException>()).Which;
        exception.StatusCode.Should().Be(401);
        exception.Message.Should().Be(detail);
    }

    [Fact]
    public async Task GetLoginOptionsAsync_gets_the_anonymous_route_and_reads_both_halves_of_the_answer()
    {
        const string responseBody = """
            {
              "localLoginEnabled": true,
              "oidcProviders": [
                { "id": "11111111-1111-4111-8111-111111111111", "name": "Authentik" }
              ]
            }
            """;
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var options = await client.GetLoginOptionsAsync(BaseUrl);

        options.LocalLoginEnabled.Should().BeTrue();
        options.OidcProviders.Select(provider => provider.Name).Should().Equal("Authentik");
        options.OidcProviders.Single().Id.Should().Be(Guid.Parse("11111111-1111-4111-8111-111111111111"));

        var call = handler.Calls.Should().ContainSingle().Which;
        call.Method.Should().Be(HttpMethod.Get);
        call.Path.Should().Be("/api/auth/login-options");
        call.Body.Should().BeEmpty();
        call.HasAuthorizationHeader.Should().BeFalse();
    }

    [Fact]
    public async Task GetLoginOptionsAsync_reports_a_server_that_has_local_login_switched_off()
    {
        const string responseBody = """
            {"localLoginEnabled": false, "oidcProviders": []}
            """;
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var options = await client.GetLoginOptionsAsync(BaseUrl);

        options.LocalLoginEnabled.Should().BeFalse();
        options.OidcProviders.Should().BeEmpty();
    }

    private const string AssertionOptionsJson =
        """{"challenge":"AAAA","allowCredentials":[{"id":"Y3JlZA","type":"public-key"}],"userVerification":"preferred"}""";

    private const string AssertionResponseJson =
        """{"id":"Y3JlZA","rawId":"Y3JlZA","type":"public-key","response":{"clientDataJSON":"eyJ0","authenticatorData":"AQID","signature":"BAUG"}}""";

    private const string AttestationResponseJson =
        """{"id":"Y3JlZA","rawId":"Y3JlZA","type":"public-key","response":{"clientDataJSON":"eyJ0","attestationObject":"o2Nm"}}""";

    private static readonly JsonSerializerOptions VerbatimNames = new();

    private static string ServerBody(object shape) => JsonSerializer.Serialize(shape, VerbatimNames);

    [Fact]
    public async Task BeginWebAuthnAssertionAsync_posts_the_challenge_and_the_binding_verifier_to_the_anonymous_begin_route()
    {
        var responseBody = ServerBody(new { challengeToken = ChallengeToken, optionsJson = AssertionOptionsJson });
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var response = await client.BeginWebAuthnAssertionAsync(
            BaseUrl,
            new WebAuthnBeginAssertionRequest(ChallengeToken) { BindingVerifier = BindingVerifier });

        response.ChallengeToken.Should().Be(
            ChallengeToken,
            "WebAuthnService returns the PARENT token back (WebAuthnService.cs:322), and verify-assertion is "
            + "keyed on that same token — a client that invented a new one would consume nothing and 401");
        response.OptionsJson.Should().Be(
            AssertionOptionsJson,
            "the options cross this seam verbatim; Credential Manager parses them, this app never does");

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be("/api/auth/2fa/webauthn/begin-assertion");
        call.HasAuthorizationHeader.Should().BeFalse(
            "the route is [AllowAnonymous] — the parent challenge token plus the binding verifier ARE the credential");

        using var body = JsonDocument.Parse(call.Body);
        body.RootElement.GetProperty("challengeToken").GetString().Should().Be(ChallengeToken);
        body.RootElement.TryGetProperty("bindingVerifier", out var verifier).Should().BeTrue(
            "the begin door is gated too, precisely so a leaked token cannot enumerate a victim's "
            + "registered security keys — and it enumerates them for FREE, because Peek consumes no attempt");
        verifier.GetString().Should().Be(BindingVerifier);
    }

    [Fact]
    public async Task VerifyWebAuthnAssertionAsync_posts_the_assertion_verbatim_with_the_binding_verifier()
    {
        var responseBody = ServerBody(new
        {
            requiresPasswordChange = false,
            requires2Fa = false,
            challengeToken = (string?)null,
            user = new
            {
                id = "11111111-1111-1111-1111-111111111111",
                userName = "alex",
                displayName = "Alex",
                email = "alex@example.com",
                mustChangePassword = false,
                roles = new[] { "Member" },
                permissions = new[] { "devices.view" },
            },
            availableMethods = (string[]?)null,
        });
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var response = await client.VerifyWebAuthnAssertionAsync(
            BaseUrl,
            new WebAuthnVerifyAssertionRequest(ChallengeToken, AssertionResponseJson) { BindingVerifier = BindingVerifier });

        response.User!.UserName.Should().Be("alex");
        response.RequiresPasswordChange.Should().BeFalse(
            "the route answers with the SAME LoginClientResponse as /api/auth/login, forced rotation included "
            + "(WebAuthnController.cs:306-311) — a client that read only User would sign a user in past a "
            + "rotation the other doors enforce");

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be("/api/auth/2fa/webauthn/verify-assertion");
        call.HasAuthorizationHeader.Should().BeFalse();

        using var body = JsonDocument.Parse(call.Body);
        body.RootElement.GetProperty("challengeToken").GetString().Should().Be(ChallengeToken);
        body.RootElement.GetProperty("assertionResponseJson").GetString().Should().Be(
            AssertionResponseJson,
            "Fido2NetLib parses this on the server; one round of re-encoding and every signature check fails");
        body.RootElement.TryGetProperty("bindingVerifier", out var verifier).Should().BeTrue();
        verifier.GetString().Should().Be(BindingVerifier);
    }

    [Theory]
    [InlineData("begin")]
    [InlineData("verify")]
    public async Task WebAuthn_assertion_doors_carry_the_servers_expired_challenge_detail_out_verbatim(string door)
    {
        using var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.Unauthorized,
            """{"status":401,"title":"Unauthorized","detail":"expired_challenge"}"""));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        Func<Task> act = door == "begin"
            ? () => client.BeginWebAuthnAssertionAsync(BaseUrl, new WebAuthnBeginAssertionRequest(ChallengeToken))
            : () => client.VerifyWebAuthnAssertionAsync(BaseUrl, new WebAuthnVerifyAssertionRequest(ChallengeToken, AssertionResponseJson));

        var exception = (await act.Should().ThrowAsync<ApiException>()).Which;
        exception.StatusCode.Should().Be(401);
        exception.Message.Should().Be(
            "expired_challenge",
            "a missing or wrong binding verifier arrives as exactly this, deliberately indistinguishable from a "
            + "genuinely dead challenge, so a stolen token yields no oracle");
    }

    [Fact]
    public async Task BeginWebAuthnEnrollmentAsync_posts_the_friendly_name_to_the_session_route()
    {
        var responseBody = ServerBody(new { challengeToken = "enrollment-token", optionsJson = AssertionOptionsJson });
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var response = await client.BeginWebAuthnEnrollmentAsync(BaseUrl, new WebAuthnBeginEnrollmentRequest("Pixel 8"));

        response.ChallengeToken.Should().Be("enrollment-token");
        response.OptionsJson.Should().Be(AssertionOptionsJson);

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be("/api/users/me/2fa/webauthn/begin-enrollment");
        call.HasAuthorizationHeader.Should().BeFalse(
            "this route needs the rv_session COOKIE, which the shared container replays — the app never sends a "
            + "bearer header, and [SessionCookieOnly] would refuse one anyway");

        using var body = JsonDocument.Parse(call.Body);
        body.RootElement.GetProperty("friendlyName").GetString().Should().Be(
            "Pixel 8",
            "the backend 400s with friendly_name_required on a blank one (WebAuthnController.cs:62-65), so a "
            + "renamed key fails every enrolment on this device");
    }

    [Fact]
    public async Task FinishWebAuthnEnrollmentAsync_posts_the_attestation_verbatim_and_reads_the_credential_back()
    {
        var responseBody = ServerBody(new
        {
            id = "22222222-2222-2222-2222-222222222222",
            friendlyName = "Pixel 8",
            transports = new[] { "internal", "hybrid" },
            createdAt = "2026-08-11T09:30:00+00:00",
            lastUsedAt = (string?)null,
            aaGuid = "33333333-3333-3333-3333-333333333333",
        });
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var credential = await client.FinishWebAuthnEnrollmentAsync(
            BaseUrl,
            new WebAuthnFinishEnrollmentRequest("enrollment-token", AttestationResponseJson));

        credential.Id.Should().Be(Guid.Parse("22222222-2222-2222-2222-222222222222"));
        credential.FriendlyName.Should().Be("Pixel 8");
        credential.Transports.Should().Equal("internal", "hybrid");
        credential.CreatedAt.Should().Be(DateTimeOffset.Parse("2026-08-11T09:30:00+00:00", CultureInfo.InvariantCulture));
        credential.LastUsedAt.Should().BeNull();
        credential.AaGuid.Should().Be(Guid.Parse("33333333-3333-3333-3333-333333333333"));

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be("/api/users/me/2fa/webauthn/finish-enrollment");

        using var body = JsonDocument.Parse(call.Body);
        body.RootElement.GetProperty("challengeToken").GetString().Should().Be("enrollment-token");
        body.RootElement.GetProperty("attestationResponseJson").GetString().Should().Be(AttestationResponseJson);
    }

    [Fact]
    public async Task WebAuthn_routes_carry_the_not_configured_detail_out_of_a_503()
    {
        using var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.ServiceUnavailable,
            """{"status":503,"title":"Service Unavailable","detail":"webauthn_not_configured"}"""));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var act = () => client.BeginWebAuthnEnrollmentAsync(BaseUrl, new WebAuthnBeginEnrollmentRequest("Pixel 8"));

        var exception = (await act.Should().ThrowAsync<ApiException>()).Which;
        exception.StatusCode.Should().Be(503);
        exception.Message.Should().Be(
            "webauthn_not_configured",
            "\"the server has no security-key support configured\" and \"something went wrong\" call for opposite "
            + "things from the user, and only this string tells them apart");
    }

    private static readonly Guid CredentialId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task Listing_credentials_calls_the_credentials_endpoint()
    {
        var responseBody = ServerBody(new[]
        {
            new
            {
                id = "22222222-2222-2222-2222-222222222222",
                friendlyName = "Pixel 8",
                transports = new[] { "internal" },
                createdAt = "2026-08-13T11:40:00+00:00",
                lastUsedAt = (string?)null,
                aaGuid = (string?)null,
            },
        });
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var credentials = await client.GetWebAuthnCredentialsAsync(BaseUrl);

        credentials.Should().ContainSingle().Which.FriendlyName.Should().Be("Pixel 8");

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Get);
        call.Path.Should().Be("/api/users/me/2fa/webauthn/credentials");
        call.Body.Should().BeEmpty();
        call.HasAuthorizationHeader.Should().BeFalse(
            "the route is [SessionCookieOnly] — the rv_session cookie the shared container replays IS the "
            + "identity, and this app has never sent a bearer header");
    }

    [Fact]
    public async Task Listing_credentials_reads_every_field_the_list_screen_renders()
    {
        var responseBody = ServerBody(new[]
        {
            new
            {
                id = "22222222-2222-2222-2222-222222222222",
                friendlyName = "Pixel 8",
                transports = new[] { "internal", "hybrid" },
                createdAt = "2026-08-13T11:40:00+00:00",
                lastUsedAt = (string?)"2026-08-13T18:05:00+00:00",
                aaGuid = (string?)"33333333-3333-3333-3333-333333333333",
            },
            new
            {
                id = "44444444-4444-4444-4444-444444444444",
                friendlyName = "Windows laptop",
                transports = Array.Empty<string>(),
                createdAt = "2026-08-11T07:00:00+00:00",
                lastUsedAt = (string?)null,
                aaGuid = (string?)null,
            },
        });
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, responseBody));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var credentials = await client.GetWebAuthnCredentialsAsync(BaseUrl);

        credentials.Should().HaveCount(2);

        var phone = credentials[0];
        phone.Id.Should().Be(CredentialId, "the row's Remove button puts this id in the DELETE path");
        phone.FriendlyName.Should().Be("Pixel 8");
        phone.Transports.Should().Equal("internal", "hybrid");
        phone.CreatedAt.Should().Be(DateTimeOffset.Parse("2026-08-13T11:40:00+00:00", CultureInfo.InvariantCulture));
        phone.LastUsedAt.Should().Be(DateTimeOffset.Parse("2026-08-13T18:05:00+00:00", CultureInfo.InvariantCulture));
        phone.AaGuid.Should().Be(Guid.Parse("33333333-3333-3333-3333-333333333333"));

        var laptop = credentials[1];
        laptop.Id.Should().Be(Guid.Parse("44444444-4444-4444-4444-444444444444"));
        laptop.FriendlyName.Should().Be("Windows laptop");
        laptop.Transports.Should().BeEmpty(
            "an authenticator that reported no transports is ordinary; the list still has to render its row");
        laptop.LastUsedAt.Should().BeNull("a passkey registered but never used yet has no last-used date");
        laptop.AaGuid.Should().BeNull();
    }

    [Fact]
    public async Task An_account_with_no_passkeys_reads_as_an_empty_list_not_a_failure()
    {
        using var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "[]"));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var credentials = await client.GetWebAuthnCredentialsAsync(BaseUrl);

        credentials.Should().BeEmpty();
    }

    [Fact]
    public async Task Revoking_a_credential_puts_the_step_up_token_on_the_wire()
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        await client.RevokeWebAuthnCredentialAsync(
            BaseUrl,
            CredentialId,
            new WebAuthnRevokeCredentialRequest("hunter2-correct-horse") { StepUpToken = "step-up-token" });

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Delete);
        call.HasAuthorizationHeader.Should().BeFalse();

        using var body = JsonDocument.Parse(call.Body);
        body.RootElement.GetProperty("currentPassword").GetString().Should().Be("hunter2-correct-horse");
        body.RootElement.TryGetProperty("stepUpToken", out var token).Should().BeTrue(
            "the DELETE door peeks the step-up token BEFORE it looks at the password (WebAuthnController.cs:248-252) "
            + "so that it is never a password oracle — a request without one never reaches the password check at all");
        token.GetString().Should().Be("step-up-token");
    }

    [Fact]
    public async Task Revoking_a_credential_targets_the_credential_id_in_the_path()
    {
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        await client.RevokeWebAuthnCredentialAsync(
            BaseUrl,
            CredentialId,
            new WebAuthnRevokeCredentialRequest("hunter2-correct-horse") { StepUpToken = "step-up-token" });

        var call = handler.Calls.Should().ContainSingle().Subject;
        call.Path.Should().Be($"/api/users/me/2fa/webauthn/credentials/{CredentialId}");
    }

    [Fact]
    public async Task Revoking_a_credential_carries_the_step_up_demand_out_verbatim()
    {
        using var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.BadRequest,
            """{"status":400,"title":"Bad Request","detail":"step_up_required"}"""));
        using var httpClient = new HttpClient(handler);
        var client = new AuthApiClient(httpClient);

        var act = () => client.RevokeWebAuthnCredentialAsync(
            BaseUrl,
            CredentialId,
            new WebAuthnRevokeCredentialRequest("hunter2-correct-horse"));

        var exception = (await act.Should().ThrowAsync<ApiException>()).Which;
        exception.StatusCode.Should().Be(400);
        exception.Message.Should().Be("step_up_required");
    }
}
