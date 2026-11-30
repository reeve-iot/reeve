using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.MultiReplicaTotp;

[Collection("IntegrationTests")]
public sealed class TwoFactorCrossReplicaApiTests : IAsyncLifetime
{
    private const string TestPassword = "TotpTestPass!123";

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private TotpReplicaApiFactory replicaA = null!;
    private TotpReplicaApiFactory replicaB = null!;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();

        replicaA = new TotpReplicaApiFactory(fixture);
        _ = replicaA.Services;
        var sharedEncryptor = replicaA.Services.GetRequiredService<TotpSecretEncryptor>();
        replicaB = new TotpReplicaApiFactory(fixture, sharedEncryptor);
        _ = replicaB.Services;
    }

    public async ValueTask DisposeAsync()
    {
        try { await replicaA.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        try { await replicaB.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        await fixture.DisposeAsync();
    }

    [Fact]
    public async Task Challenge_issued_on_replica_A_can_be_verified_on_replica_B()
    {
        var userName = $"xreplica-{Guid.NewGuid():N}";
        var (userId, _) = await replicaA.SeedTestUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;

        using var clientA = replicaA.CreateClient();
        using var clientB = replicaB.CreateClient();

        var bindingVerifier = NewVerifier();

        var secretBytes = await EnrolAndConfirmAsync(clientA, userId);

        var loginResp = await clientA.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword) { BindingVerifier = bindingVerifier });
        loginResp.EnsureSuccessStatusCode();
        var loginPayload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        loginPayload.Should().NotBeNull();
        loginPayload!.Requires2Fa.Should().BeTrue("user has confirmed 2FA so login must challenge");
        loginPayload.ChallengeToken.Should().NotBeNullOrWhiteSpace();
        loginPayload.User.Should().BeNull("session must not be issued until 2FA is verified");

        var freshTotp = CurrentCode(secretBytes);
        var verifyResp = await clientB.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(loginPayload.ChallengeToken!, freshTotp) { BindingVerifier = bindingVerifier });

        var diagnosticBody = await verifyResp.Content.ReadAsStringAsync();
        verifyResp.StatusCode.Should().Be(HttpStatusCode.OK,
            $"challenge issued on replica A must be resolvable on replica B " +
            $"and the binding must be carried by the CLIENT, not by replica-local state. " +
            $"Response body: {diagnosticBody}. Captured server exception: {replicaB.LastUnhandledException}");
        var verifyPayload = await verifyResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        verifyPayload!.User.Should().NotBeNull("session must be issued on the resolving replica");
    }

    [Fact]
    public async Task A_challenge_from_replica_A_is_refused_on_replica_B_when_the_verifier_is_wrong()
    {
        var userName = $"xbrowser-{Guid.NewGuid():N}";
        var (userId, _) = await replicaA.SeedTestUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;

        using var clientA = replicaA.CreateClient();
        using var clientB = replicaB.CreateClient();

        var secretBytes = await EnrolAndConfirmAsync(clientA, userId);
        var ownerVerifier = NewVerifier();

        var loginResp = await clientA.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword) { BindingVerifier = ownerVerifier });
        loginResp.EnsureSuccessStatusCode();
        var token = (await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>())!.ChallengeToken!;
        token.Should().NotBeNullOrWhiteSpace();

        var wrong = await clientB.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(token, CurrentCode(secretBytes)) { BindingVerifier = NewVerifier() });

        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the binding must cross replicas with the client and STILL refuse a different client; " +
            $"got {wrong.StatusCode} with body {await wrong.Content.ReadAsStringAsync()}");

        var right = await clientB.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(token, CurrentCode(secretBytes)) { BindingVerifier = ownerVerifier });
        right.StatusCode.Should().Be(HttpStatusCode.OK,
            $"a wrong binding is not a wrong code and must never spend the owner's budget. " +
            $"Response body: {await right.Content.ReadAsStringAsync()}. " +
            $"Captured server exception: {replicaB.LastUnhandledException}");
    }

    [Fact]
    public async Task A_step_up_token_minted_on_replica_A_is_redeemed_on_replica_B()
    {
        var userName = $"stepup-xreplica-{Guid.NewGuid():N}";
        var (userId, _) = await replicaA.SeedTestUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;

        using var clientA = replicaA.CreateClient();
        using var clientB = replicaB.CreateClient();

        var stepUpToken = await clientA.MintStepUpTokenWithPasswordAsync("add_factor", TestPassword);

        var enroll = await clientB.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
        enroll.StatusCode.Should().Be(HttpStatusCode.OK,
            $"a token minted on replica A must open the gated door on replica B. " +
            $"Response body: {await enroll.Content.ReadAsStringAsync()}");
        var enrollment = await enroll.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();

        var confirm = await clientB.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new TotpVerifyEnrollmentRequest(CurrentCode(Base32Encoding.ToBytes(enrollment!.Secret))) { StepUpToken = stepUpToken });
        confirm.StatusCode.Should().Be(HttpStatusCode.NoContent,
            $"and replica B must be able to redeem it. Response body: {await confirm.Content.ReadAsStringAsync()}");
    }

    private async Task<byte[]> EnrolAndConfirmAsync(HttpClient client, Guid userId)
    {
        var stepUpToken = await client.MintStepUpTokenWithPasswordAsync("add_factor", TestPassword);

        var enrollResp = await client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
        enrollResp.EnsureSuccessStatusCode();
        var enrollment = await enrollResp.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();
        enrollment.Should().NotBeNull();

        var secretBytes = Base32Encoding.ToBytes(enrollment!.Secret);
        var verifyEnroll = await client.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new TotpVerifyEnrollmentRequest(CurrentCode(secretBytes)) { StepUpToken = stepUpToken });
        verifyEnroll.EnsureSuccessStatusCode();

        await ResetLastUsedStepCounterAsync(userId);
        return secretBytes;
    }

    private string CurrentCode(byte[] secretBytes) =>
        new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(replicaA.Clock.UtcNow.UtcDateTime);

    private static string NewVerifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private async Task ResetLastUsedStepCounterAsync(Guid userId)
    {
        using var scope = replicaA.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var enrollment = await dbContext.UserTotpEnrollments.SingleOrDefaultAsync(e => e.UserId == userId);
        if (enrollment is not null)
        {
            enrollment.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
            await dbContext.SaveChangesAsync();
        }
    }
}
