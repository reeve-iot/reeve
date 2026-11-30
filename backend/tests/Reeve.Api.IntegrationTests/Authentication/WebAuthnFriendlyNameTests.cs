using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class WebAuthnFriendlyNameTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private const string TestPassword = "WebAuthnName!88";
    private readonly Guid originalUserId = TestAuthHandler.UserId;

    private const int FirstRefusedLength = 101;

    private const int WithinTheOldContractBound = 150;

    public WebAuthnFriendlyNameTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = originalUserId;
        client.Dispose();
    }

    private async Task<Guid> ArrangeUserWithSessionAsync()
    {
        var name = $"webauthn-name-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(name, SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;
        return userId;
    }

    private Task<string> MintAddFactorTokenAsync() =>
        client.MintStepUpTokenWithPasswordAsync("add_factor", TestPassword);

    private async Task<Guid> SeedCredentialAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var credentialId = new byte[64];
        var publicKey = new byte[77];
        Random.Shared.NextBytes(credentialId);
        Random.Shared.NextBytes(publicKey);

        var entity = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: credentialId,
            publicKey: publicKey,
            signCount: 0,
            aaGuid: Guid.NewGuid(),
            transports: new[] { "internal" },
            friendlyName: "Seeded Key",
            attestationFormat: "none",
            userVerified: true,
            createdAtUtc: DateTimeOffset.UtcNow);
        db.UserWebAuthnCredentials.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }

    [Theory]
    [InlineData(FirstRefusedLength)]
    [InlineData(WithinTheOldContractBound)]
    public async Task A_name_longer_than_the_stored_column_is_refused_at_the_contract_boundary(int length)
    {
        await ArrangeUserWithSessionAsync();

        var response = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest(new string('a', length)));

        response.StatusCode.Should().Be(
            HttpStatusCode.BadRequest,
            "a name longer than the 100-character column every other layer enforces must be refused");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(
            "errors",
            "the refusal must come from model validation, which produces a field-keyed " +
            "ValidationProblemDetails, rather than from an ArgumentException thrown deep in the service");
    }

    [Fact]
    public async Task A_name_at_the_limit_is_not_refused_for_its_length()
    {
        await ArrangeUserWithSessionAsync();

        var response = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest(new string('a', 100))
            {
                StepUpToken = await MintAddFactorTokenAsync(),
            });

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(
            "maximum length",
            "100 characters is exactly what the column and the domain invariant allow");
    }

    [Fact]
    public async Task The_enrollment_door_never_hands_the_client_a_raw_exception_message()
    {
        await ArrangeUserWithSessionAsync();

        var response = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest(new string('a', WithinTheOldContractBound))
            {
                StepUpToken = await MintAddFactorTokenAsync(),
            });

        var body = await response.Content.ReadAsStringAsync();
        AssertNoRawExceptionText(body);
    }

    [Fact]
    public async Task The_rename_door_never_hands_the_client_a_raw_exception_message()
    {
        var userId = await ArrangeUserWithSessionAsync();
        var credentialId = await SeedCredentialAsync(userId);

        var response = await client.PatchAsJsonAsync(
            $"/api/users/me/2fa/webauthn/credentials/{credentialId}",
            new WebAuthnRenameCredentialRequest(new string('a', WithinTheOldContractBound)));

        var body = await response.Content.ReadAsStringAsync();
        AssertNoRawExceptionText(body);
    }

    private static void AssertNoRawExceptionText(string body)
    {
        body.Should().NotContain(
            "(Parameter '",
            "that suffix is appended by ArgumentException itself and exists in no authored copy, so " +
            "its presence means ScrubParameterSuffix has stopped working");
        body.Should().NotContain(
            "must be at most",
            "the service's internal ArgumentException wording must not reach the client either");
    }
}
