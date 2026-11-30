using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class TwoFactorApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    private const string TestPassword = "TotpTestPass!123";

    public TwoFactorApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<(Guid UserId, string UserName)> ArrangeFreshUserWithPasswordAsync()
    {
        var userName = $"2fa-user-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;
        return (userId, userName);
    }

    private string? enrolmentStepUpToken;

    private async Task<TotpEnrollClientResponse> EnrollAsync()
    {
        enrolmentStepUpToken = await client.MintStepUpTokenWithPasswordAsync("add_factor", TestPassword);

        var response = await client.PostAsJsonAsync(
            "/api/users/me/2fa/enroll", new { stepUpToken = enrolmentStepUpToken });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();
        result.Should().NotBeNull();
        return result!;
    }

    private async Task<HttpResponseMessage> VerifyEnrollmentAsync(string totp, string? stepUpToken = null)
    {
        var token = stepUpToken ?? enrolmentStepUpToken;
        token.Should().NotBeNull("verify-enrollment is gated; the test must hold a live add_factor token");
        return await client.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new TotpVerifyEnrollmentRequest(totp) { StepUpToken = token });
    }

    private static string NewVerifier() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private async Task<LoginClientResponse> LoginAsync(string userName, string password, string bindingVerifier)
    {
        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, password) { BindingVerifier = bindingVerifier });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<LoginClientResponse>();
        result.Should().NotBeNull();
        return result!;
    }

    private async Task<(IReadOnlyList<string> BackupCodes, string Secret)> DoFullEnrollAsync()
    {
        var enrollResponse = await EnrollAsync();
        var secretBytes = Base32Encoding.ToBytes(enrollResponse.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
        var verifyResponse = await VerifyEnrollmentAsync(code);
        verifyResponse.EnsureSuccessStatusCode();

        await ResetLastUsedStepCounterAsync();

        return (enrollResponse.BackupCodes, enrollResponse.Secret);
    }

    private async Task ResetLastUsedStepCounterAsync()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var enrollment = await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == TestAuthHandler.UserId);
        if (enrollment is not null)
        {
            enrollment.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
            await dbContext.SaveChangesAsync();
        }
    }

    private string ComputeTotp(string base32Secret)
    {
        var secretBytes = Base32Encoding.ToBytes(base32Secret);
        return new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
    }

    [Fact]
    public async Task Full_lifecycle_enroll_confirm_login_verify_2fa_session_issued()
    {
        var (_, userName) = await ArrangeFreshUserWithPasswordAsync();

        var (_, secret) = await DoFullEnrollAsync();

        var verifier = NewVerifier();
        var loginPayload = await LoginAsync(userName, TestPassword, verifier);
        loginPayload.Requires2Fa.Should().BeTrue("user with confirmed 2FA enrollment should be challenged");
        loginPayload.ChallengeToken.Should().NotBeNullOrWhiteSpace();
        loginPayload.User.Should().BeNull("session should NOT be issued until 2FA is verified");

        var totpCode = ComputeTotp(secret);
        var verifyResponse = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(loginPayload.ChallengeToken!, totpCode) { BindingVerifier = verifier });

        verifyResponse.StatusCode.Should().Be(HttpStatusCode.OK, "valid TOTP should complete login");
        var verifyPayload = await verifyResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        verifyPayload!.User.Should().NotBeNull("session must be issued after successful 2FA verify");

        verifyResponse.Headers.Should().ContainKey("Set-Cookie", "session cookie must be set in response header");

        var meResponse = await client.GetAsync("/api/auth/me");
        meResponse.StatusCode.Should().Be(HttpStatusCode.OK, "session cookie should grant access to authenticated endpoints");
    }

    [Fact]
    public async Task Backup_code_accepted_first_time_rejected_second_time()
    {
        var (_, userName) = await ArrangeFreshUserWithPasswordAsync();
        var (backupCodes, _) = await DoFullEnrollAsync();
        var firstBackupCode = backupCodes[0];

        var verifier = NewVerifier();
        var loginPayload1 = await LoginAsync(userName, TestPassword, verifier);
        loginPayload1.Requires2Fa.Should().BeTrue();

        var verifyResponse1 = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(loginPayload1.ChallengeToken!, BackupCode: firstBackupCode) { BindingVerifier = verifier });
        verifyResponse1.StatusCode.Should().Be(HttpStatusCode.OK, "first backup code usage should succeed");

        await client.PostAsync("/api/auth/logout", null);

        var loginPayload2 = await LoginAsync(userName, TestPassword, verifier);
        loginPayload2.Requires2Fa.Should().BeTrue();

        var verifyResponse2 = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(loginPayload2.ChallengeToken!, BackupCode: firstBackupCode) { BindingVerifier = verifier });
        verifyResponse2.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "a consumed backup code must be rejected (single-use)");
    }

    [Fact]
    public async Task Replay_same_totp_within_window_rejected()
    {
        var (_, userName) = await ArrangeFreshUserWithPasswordAsync();
        var (_, secret) = await DoFullEnrollAsync();

        var verifier = NewVerifier();
        var loginPayload1 = await LoginAsync(userName, TestPassword, verifier);
        loginPayload1.Requires2Fa.Should().BeTrue();

        var totpCode = ComputeTotp(secret);
        var verifyResponse1 = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(loginPayload1.ChallengeToken!, totpCode) { BindingVerifier = verifier });
        verifyResponse1.StatusCode.Should().Be(HttpStatusCode.OK, "first TOTP presentation should succeed");

        await client.PostAsync("/api/auth/logout", null);

        var loginPayload2 = await LoginAsync(userName, TestPassword, verifier);
        loginPayload2.Requires2Fa.Should().BeTrue();

        var verifyResponse2 = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(loginPayload2.ChallengeToken!, totpCode) { BindingVerifier = verifier });
        verifyResponse2.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "a TOTP used in a prior step must be rejected as replay even via a new challenge token");
    }

    [Fact]
    public async Task Expired_or_invalid_challenge_token_returns_401_challenge_expired()
    {
        var response = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest("this-token-does-not-exist", "123456"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "invalid/expired challenge token must return 401");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("challenge_expired", "body must include the challenge_expired reason");
    }

    [Fact]
    public async Task Rate_limit_5_wrong_attempts_then_6th_returns_429()
    {
        var (_, userName) = await ArrangeFreshUserWithPasswordAsync();
        await DoFullEnrollAsync();

        var verifier = NewVerifier();
        var loginPayload = await LoginAsync(userName, TestPassword, verifier);
        loginPayload.Requires2Fa.Should().BeTrue();
        var challengeToken = loginPayload.ChallengeToken!;

        for (var i = 0; i < 5; i++)
        {
            var badResponse = await client.PostAsJsonAsync(
                "/api/auth/2fa/verify",
                new TotpLoginVerifyRequest(challengeToken, "000000") { BindingVerifier = verifier });
            badResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                $"attempt {i + 1} with wrong code should return 401 (not yet rate-limited)");
        }

        var rateLimitedResponse = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken, "000000") { BindingVerifier = verifier });
        rateLimitedResponse.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            "6th wrong attempt must be rate-limited with 429");

        var (_, secret) = (await GetEnrollmentForCurrentUserAsync(), (string)null!);
        var tokenInvalidatedResponse = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken, "000000") { BindingVerifier = verifier });
        tokenInvalidatedResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "after rate-limit exhaustion, subsequent attempts on the same token must also fail (token invalidated)");
    }

    [Fact]
    public async Task Disable_with_wrong_password_returns_401()
    {
        var (_, _) = await ArrangeFreshUserWithPasswordAsync();
        var (backupCodes, _) = await DoFullEnrollAsync();

        var stepUpToken = await client.MintStepUpTokenAsync("disable_2fa", backupCodes[0]);

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, "/api/users/me/2fa")
            {
                Content = JsonContent.Create(
                    new TotpDisableRequest("wrong-password") { StepUpToken = stepUpToken })
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "disable with wrong password must return 401");
    }

    [Fact]
    public async Task Disable_with_correct_password_removes_2fa_and_next_login_issues_session_directly()
    {
        var (_, userName) = await ArrangeFreshUserWithPasswordAsync();
        var (backupCodes, _) = await DoFullEnrollAsync();

        var verifier = NewVerifier();
        var loginBefore = await LoginAsync(userName, TestPassword, verifier);
        loginBefore.Requires2Fa.Should().BeTrue("2FA should be active before disable");

        var stepUpToken = await client.MintStepUpTokenAsync("disable_2fa", backupCodes[0]);
        var disableResponse = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, "/api/users/me/2fa")
            {
                Content = JsonContent.Create(
                    new TotpDisableRequest(TestPassword) { StepUpToken = stepUpToken })
            });
        disableResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "disable with correct password should succeed");

        await client.PostAsync("/api/auth/logout", null);
        var loginAfter = await LoginAsync(userName, TestPassword, verifier);
        loginAfter.Requires2Fa.Should().BeFalse("after 2FA disable, login should return session directly");
        loginAfter.User.Should().NotBeNull("session should be issued without 2FA challenge after disable");
    }

    [Fact]
    public async Task User_B_without_2fa_login_issues_session_directly_regardless_of_user_A_enrollment()
    {
        var (_, userAName) = await ArrangeFreshUserWithPasswordAsync();
        await DoFullEnrollAsync();

        var userBName = $"2fa-user-b-{Guid.NewGuid():N}";
        await factory.CreateUserWithPasswordAsync(userBName, SeedIds.HouseholdMemberRoleId, TestPassword);

        var loginPayload = await LoginAsync(userBName, TestPassword, NewVerifier());
        loginPayload.Requires2Fa.Should().BeFalse("user B without 2FA should not be challenged (two-user isolation)");
        loginPayload.User.Should().NotBeNull("user B should receive a session directly");
    }

    [Fact]
    public async Task Second_enroll_when_already_confirmed_returns_409()
    {
        await ArrangeFreshUserWithPasswordAsync();
        var (_, secret) = await DoFullEnrollAsync();

        var stepUpToken = await client.MintStepUpTokenWithTotpAsync("add_factor", ComputeTotp(secret));

        var response = await client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
        response.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "re-enrollment when already confirmed must return 409");
    }

    [Fact]
    public async Task Second_verify_enrollment_when_already_confirmed_returns_409()
    {
        await ArrangeFreshUserWithPasswordAsync();
        var (_, secret) = await DoFullEnrollAsync();

        var stepUpToken = await client.MintStepUpTokenWithTotpAsync("add_factor", ComputeTotp(secret));
        var response = await VerifyEnrollmentAsync(ComputeTotp(secret), stepUpToken);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "confirming an already-confirmed enrollment must return 409 like POST /2fa/enroll does, "
            + "not surface TotpAlreadyEnrolledException as an unhandled 500");

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Detail.Should().Be(new TotpAlreadyEnrolledException().Message,
            "the 409 body must match what Enroll returns for the same exception");
    }

    [Fact]
    public async Task Verify_enrollment_409_does_not_disturb_the_confirmed_enrollment()
    {
        await ArrangeFreshUserWithPasswordAsync();
        var (_, secret) = await DoFullEnrollAsync();

        var stepUpToken = await client.MintStepUpTokenWithTotpAsync("add_factor", ComputeTotp(secret));

        var response = await VerifyEnrollmentAsync(ComputeTotp(secret), stepUpToken);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var statusResponse = await client.GetAsync("/api/users/me/2fa/status");
        statusResponse.EnsureSuccessStatusCode();
        var status = await statusResponse.Content.ReadFromJsonAsync<TotpStatusClientResponse>();
        status!.Confirmed.Should().BeTrue("the rejected retry must not undo the confirmation");
        status.RemainingBackupCodes.Should().Be(10, "a rejected retry must not consume a backup code");
    }

    [Fact]
    public async Task Status_endpoint_returns_enrolled_true_after_confirmation()
    {
        await ArrangeFreshUserWithPasswordAsync();

        var beforeResponse = await client.GetAsync("/api/users/me/2fa/status");
        beforeResponse.EnsureSuccessStatusCode();
        var beforeStatus = await beforeResponse.Content.ReadFromJsonAsync<TotpStatusClientResponse>();
        beforeStatus!.Enrolled.Should().BeFalse();

        await DoFullEnrollAsync();

        var afterResponse = await client.GetAsync("/api/users/me/2fa/status");
        afterResponse.EnsureSuccessStatusCode();
        var afterStatus = await afterResponse.Content.ReadFromJsonAsync<TotpStatusClientResponse>();
        afterStatus!.Enrolled.Should().BeTrue();
        afterStatus.Confirmed.Should().BeTrue();
        afterStatus.RemainingBackupCodes.Should().Be(10, "all 10 backup codes should be available initially");
    }

    [Fact]
    public async Task Enroll_returns_10_backup_codes_matching_expected_format()
    {
        await ArrangeFreshUserWithPasswordAsync();
        var enrollResponse = await EnrollAsync();

        enrollResponse.BackupCodes.Should().HaveCount(10, "enrollment must return exactly 10 backup codes");
        foreach (var code in enrollResponse.BackupCodes)
        {
            code.Should().MatchRegex(@"^[A-Z2-9]{5}-[A-Z2-9]{5}$",
                "each backup code must match XXXXX-XXXXX format");
        }
    }

    [Fact]
    public async Task Enroll_returns_valid_base32_secret_of_160_bits()
    {
        await ArrangeFreshUserWithPasswordAsync();
        var enrollResponse = await EnrollAsync();

        enrollResponse.Secret.Should().HaveLength(32, "secret must be 32-char base32 (160 bits)");
        enrollResponse.Secret.Should().MatchRegex(@"^[A-Z2-7]+=*$", "secret must be valid base32 encoding");
        enrollResponse.QrCodeUrl.Should().StartWith("otpauth://totp/", "QR code URL must be a valid otpauth:// URI");
    }

    [Fact]
    public async Task Status_endpoint_never_returns_secret_or_ciphertext()
    {
        await ArrangeFreshUserWithPasswordAsync();
        var enrollResponse = await EnrollAsync();
        var secretBytes = Base32Encoding.ToBytes(enrollResponse.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
        await VerifyEnrollmentAsync(code);

        var statusResponse = await client.GetAsync("/api/users/me/2fa/status");
        var statusBody = await statusResponse.Content.ReadAsStringAsync();

        statusBody.Should().NotContain(enrollResponse.Secret,
            "GET /api/users/me/2fa/status must never return the raw secret");
    }

    [Fact]
    public async Task Disable_without_current_password_returns_400()
    {
        await ArrangeFreshUserWithPasswordAsync();
        var (backupCodes, _) = await DoFullEnrollAsync();

        var stepUpToken = await client.MintStepUpTokenAsync("disable_2fa", backupCodes[0]);

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, "/api/users/me/2fa")
            {
                Content = JsonContent.Create(
                    new TotpDisableRequest(string.Empty) { StepUpToken = stepUpToken })
            });

        var statusCode = (int)response.StatusCode;
        statusCode.Should().BeOneOf(new[] { 400, 401 },
            "disable without a password must be rejected");
        (await response.ReadDetailAsync()).Should().Be("current_password_required",
            "the refusal must be the password gate, not the step-up gate one line above it");
    }

    [Fact]
    public async Task VerifyEnrollment_with_wrong_code_returns_400()
    {
        await ArrangeFreshUserWithPasswordAsync();
        await EnrollAsync();

        var response = await VerifyEnrollmentAsync("000000");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "wrong enrollment code must return 400 with enrollment_unconfirmed");
    }

    [Fact]
    public async Task Login_refuses_to_mint_a_2fa_challenge_when_the_client_sends_no_binding_verifier()
    {
        var (_, userName) = await ArrangeFreshUserWithPasswordAsync();
        await DoFullEnrollAsync();

        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Detail.Should().Be("binding_verifier_required");
    }

    [Fact]
    public async Task Login_without_2fa_still_succeeds_when_the_client_sends_no_binding_verifier()
    {
        var (_, userName) = await ArrangeFreshUserWithPasswordAsync();

        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.Requires2Fa.Should().BeFalse();
        payload.User.Should().NotBeNull("an account with no second factor never reaches the mint");
    }

    private async Task<UserTotpEnrollment?> GetEnrollmentForCurrentUserAsync()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.UserTotpEnrollments
            .SingleOrDefaultAsync(e => e.UserId == TestAuthHandler.UserId);
    }
}
