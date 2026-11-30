using System.Net;
using AwesomeAssertions;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class WebAuthnRevokeStepUpTests : IDisposable
{
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public WebAuthnRevokeStepUpTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    private static string Route(Guid credentialId) =>
        $"api/users/me/2fa/webauthn/credentials/{credentialId}";

    [Fact]
    public async Task Revoking_a_credential_is_refused_without_a_step_up_token()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;

        var response = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = Password }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task A_wrong_password_without_a_step_up_token_reveals_nothing_about_the_password()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;

        var wrongPassword = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = "WrongPassword!99" }));

        wrongPassword.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a wrong password must not be distinguishable from any other tokenless call");
        (await wrongPassword.ReadDetailAsync()).Should().Be("step_up_required");

        var emptyPassword = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = "" }));

        emptyPassword.StatusCode.Should().Be(wrongPassword.StatusCode);
        (await emptyPassword.ReadDetailAsync()).Should().Be("step_up_required",
            "an empty password must answer exactly as a wrong one does until a factor is proved");

        var token = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[0]);
        var afterStepUp = await client.SendAsync(
            Delete(Route(arrangement.CredentialId),
                   new { currentPassword = "WrongPassword!99", stepUpToken = token }));

        afterStepUp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Revoking_is_refused_with_a_token_minted_to_disable()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("disable_2fa", arrangement.BackupCodes[0]);

        var response = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = Password, stepUpToken = token }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Revoking_succeeds_with_a_matching_token_and_spends_it()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[0]);

        var first = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = Password, stepUpToken = token }));
        first.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var replay = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = Password, stepUpToken = token }));
        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await replay.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task A_wrong_password_does_not_burn_the_step_up_token()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[0]);

        var wrong = await client.SendAsync(
            Delete(Route(arrangement.CredentialId),
                   new { currentPassword = "WrongPassword!99", stepUpToken = token }));
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var retry = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = Password, stepUpToken = token }));
        retry.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task An_unknown_credential_does_not_burn_the_step_up_token()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[0]);

        var missing = await client.SendAsync(
            Delete(Route(Guid.NewGuid()), new { currentPassword = Password, stepUpToken = token }));
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await missing.ReadDetailAsync()).Should().Be("credential_not_found");

        var retry = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = Password, stepUpToken = token }));
        retry.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_second_credential_needs_its_own_token()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var second = await factory.SeedPasskeyAsync(arrangement.UserId, "Second Key");

        var token = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[0]);
        var first = await client.SendAsync(
            Delete(Route(arrangement.CredentialId), new { currentPassword = Password, stepUpToken = token }));
        first.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var reuse = await client.SendAsync(
            Delete(Route(second), new { currentPassword = Password, stepUpToken = token }));
        reuse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await reuse.ReadDetailAsync()).Should().Be("step_up_required");

        var fresh = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[1]);
        var second_revoke = await client.SendAsync(
            Delete(Route(second), new { currentPassword = Password, stepUpToken = fresh }));
        second_revoke.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
