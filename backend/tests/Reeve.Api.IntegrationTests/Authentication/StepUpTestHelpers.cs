using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

namespace Reeve.Api.IntegrationTests.Authentication;

internal static class StepUpTestHelpers
{
    internal const string Password = "StepUpShared!123";

    internal sealed record StepUpArrangement(
        HttpClient Client,
        Guid UserId,
        string UserName,
        string Secret,
        IReadOnlyList<string> BackupCodes,
        Guid CredentialId);

    internal static async Task<StepUpArrangement> ArrangeUserWithTotpAndCodesAsync(this ReeveApiFactory factory)
    {
        var userName = $"step-up-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, Password);

        using var scope = factory.Services.CreateScope();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();

        var enrollment = await totpService.BeginEnrollmentAsync(userId, cancellationToken: CancellationToken.None);
        await totpService.ConfirmEnrollmentAsync(userId, factory.ComputeTotp(enrollment.Secret), cancellationToken: CancellationToken.None);

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var persisted = await dbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        persisted.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
        await dbContext.SaveChangesAsync();

        TestAuthHandler.UserId = userId;
        return new StepUpArrangement(
            factory.CreateClient(), userId, userName, enrollment.Secret, enrollment.BackupCodes, Guid.Empty);
    }

    internal static async Task<StepUpArrangement> ArrangeUserWithPasskeyAsync(this ReeveApiFactory factory)
    {
        var userName = $"step-up-passkey-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, Password);

        var credentialId = await factory.SeedPasskeyAsync(userId);

        TestAuthHandler.UserId = userId;
        return new StepUpArrangement(
            factory.CreateClient(), userId, userName, string.Empty, [], credentialId);
    }

    internal static async Task<StepUpArrangement> ArrangeUserWithPasskeyAndCodesAsync(this ReeveApiFactory factory)
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        var codes = await factory.MintBackupCodesAsync(arrangement.UserId);
        return arrangement with { BackupCodes = codes };
    }

    internal static async Task<EnrolmentArrangement> ArrangeUserWithPasswordAsync(
        this ReeveApiFactory factory, string? password = null)
    {
        var userName = $"enrol-{Guid.NewGuid():N}";
        var effectivePassword = password ?? Password;
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, effectivePassword);

        TestAuthHandler.UserId = userId;
        return new EnrolmentArrangement(factory, factory.CreateClient(), userId, userName, effectivePassword);
    }

    internal static async Task<EnrolmentArrangement> ArrangePasswordlessUserWithOneLinkAsync(
        this ReeveApiFactory factory)
    {
        var ceremony = await factory.ArrangeStepUpProviderCeremonyAsync(
            sessionUser: "passwordless", purpose: "create_password", linkAliceToOtherIssuer: false);

        return new EnrolmentArrangement(
            factory, ceremony.Client, ceremony.AliceUserId, ceremony.AliceUserName, Password: null)
        {
            ProviderCeremony = ceremony,
        };
    }

    internal static async Task EnsurePasswordAsync(
        this ReeveApiFactory factory, Guid userId, string password)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        if (await dbContext.LocalCredentials.AnyAsync(c => c.UserId == userId))
        {
            return;
        }

        var hasher = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.IPasswordHasher>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
        dbContext.LocalCredentials.Add(new LocalCredential(
            userId, hasher.HashPassword(password), false, false, clock.UtcNow, null));
        await dbContext.SaveChangesAsync();
    }

    internal static async Task ClearPasswordAsync(this ReeveApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var credential = await dbContext.LocalCredentials.SingleOrDefaultAsync(c => c.UserId == userId);
        credential.Should().NotBeNull("the arrangement is meaningless if there was no password to remove");
        dbContext.LocalCredentials.Remove(credential!);
        await dbContext.SaveChangesAsync();
    }

    internal static async Task<StepUpArrangement> ArrangePasswordlessUserWithTotpAndCodesAsync(
        this ReeveApiFactory factory)
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        await factory.ClearPasswordAsync(arrangement.UserId);
        return arrangement;
    }

    internal static async Task<StepUpArrangement> ArrangePasswordlessUserWithPasskeyAndCodesAsync(
        this ReeveApiFactory factory)
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        await factory.ClearPasswordAsync(arrangement.UserId);
        return arrangement;
    }

    internal static async Task<Guid> SeedPasskeyAsync(
        this ReeveApiFactory factory, Guid userId, string friendlyName = "Seeded Key")
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var credential = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: RandomNumberGenerator.GetBytes(64),
            publicKey: RandomNumberGenerator.GetBytes(77),
            signCount: 0,
            aaGuid: Guid.NewGuid(),
            transports: ["usb"],
            friendlyName: friendlyName,
            attestationFormat: "none",
            userVerified: false,
            createdAtUtc: DateTimeOffset.UtcNow);

        dbContext.UserWebAuthnCredentials.Add(credential);
        await dbContext.SaveChangesAsync();
        return credential.Id;
    }

    internal static async Task<IReadOnlyList<string>> MintBackupCodesAsync(
        this ReeveApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var backupCodes = scope.ServiceProvider.GetRequiredService<IBackupCodeService>();
        var codes = await backupCodes.EnsureCodesAsync(userId);
        codes.Should().NotBeEmpty("the arrangement is meaningless if nothing was minted");
        return codes;
    }

    internal static async Task<string> MintStepUpTokenAsync(
        this HttpClient client, string purpose, string backupCode)
    {
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest(purpose) { BindingVerifier = verifier });

        var verify = await client.PostJsonAsync<StepUpVerifyResponse>(
            "/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken, BackupCode: backupCode) { BindingVerifier = verifier });

        return verify.StepUpToken;
    }

    internal static async Task<string> MintStepUpTokenWithPasswordAsync(
        this HttpClient client, string purpose, string password)
    {
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest(purpose) { BindingVerifier = verifier });

        var verify = await client.PostJsonAsync<StepUpVerifyResponse>(
            "/api/users/me/step-up/verify-password",
            new StepUpVerifyRequest(begin.ChallengeToken) { BindingVerifier = verifier, Password = password });

        return verify.StepUpToken;
    }

    internal static async Task<string> MintStepUpTokenWithTotpAsync(
        this HttpClient client, string purpose, string totp)
    {
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest(purpose) { BindingVerifier = verifier });

        var verify = await client.PostJsonAsync<StepUpVerifyResponse>(
            "/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken, Totp: totp) { BindingVerifier = verifier });

        return verify.StepUpToken;
    }

    internal static HttpRequestMessage Delete(string route, object body) =>
        new(HttpMethod.Delete, route.StartsWith('/') ? route : "/" + route)
        {
            Content = JsonContent.Create(body)
        };

    internal static async Task<string?> ReadDetailAsync(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProblemDetails>())?.Detail;

    internal static async Task<T> PostJsonAsync<T>(this HttpClient client, string route, object body)
    {
        var response = await client.PostAsJsonAsync(route, body);
        response.StatusCode.Should().Be(
            HttpStatusCode.OK,
            $"POST {route} must succeed; body was {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    internal static async Task<bool> RedeemAsync(this ReeveApiFactory factory, string token, Guid userId, StepUpPurpose purpose)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IStepUpService>().TryRedeemAsync(token, userId, purpose);
    }

    internal static string NewVerifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    internal static string ComputeTotp(this ReeveApiFactory factory, string base32Secret) =>
        new Totp(Base32Encoding.ToBytes(base32Secret), step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
}

internal sealed record EnrolmentArrangement(
    ReeveApiFactory Factory,
    HttpClient Client,
    Guid UserId,
    string UserName,
    string? Password) : IDisposable
{
    public StepUpProviderCeremony? ProviderCeremony { get; init; }

    public void Dispose()
    {
        if (ProviderCeremony is not null)
        {
            ProviderCeremony.Dispose();
            return;
        }

        Client.Dispose();
    }

    public Task<string> MintStepUpTokenAsync(string purpose) =>
        ProviderCeremony is { } ceremony
            ? ceremony.MintTokenForAsync(purpose)
            : Client.MintStepUpTokenWithPasswordAsync(
                purpose,
                Password ?? throw new InvalidOperationException(
                    "An arrangement with neither a password nor a provider ceremony cannot step up at all."));

    public async Task<SignInMethodSnapshot> SignInMethodsAsync()
    {
        var services = ProviderCeremony?.Services ?? Factory.Services;
        using var scope = services.CreateScope();
        return await scope.ServiceProvider
            .GetRequiredService<ISignInMethodReader>()
            .ReadAsync(UserId);
    }

    public string CurrentTotpCode()
    {
        using var scope = Factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var encryptor = scope.ServiceProvider.GetRequiredService<TotpSecretEncryptor>();

        var enrollment = dbContext.UserTotpEnrollments.AsNoTracking().Single(e => e.UserId == UserId);
        var secretBytes = encryptor.Decrypt(enrollment.SecretCiphertext);
        try
        {
            return new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
                .ComputeTotp(Factory.Clock.UtcNow.UtcDateTime);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    public async Task CompleteEnrolmentAsync(string stepUpToken)
    {
        var enroll = await Client.PostAsJsonAsync(
            "/api/users/me/2fa/enroll", new { stepUpToken });
        enroll.StatusCode.Should().Be(HttpStatusCode.OK,
            "the arrangement is meaningless without a real enrolment; body was {0}",
            await enroll.Content.ReadAsStringAsync());

        var confirm = await Client.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new { totp = CurrentTotpCode(), stepUpToken });
        confirm.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "body was {0}", await confirm.Content.ReadAsStringAsync());
    }
}
