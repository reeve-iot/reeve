using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class PasswordlessRemovalDoorsTests : IDisposable
{
    private const string DisableRoute = "api/users/me/2fa";
    private const string RegenerateRoute = "/api/users/me/2fa/backup-codes/regenerate";
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public PasswordlessRemovalDoorsTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    private static string RevokeRoute(Guid credentialId) =>
        $"api/users/me/2fa/webauthn/credentials/{credentialId}";

    [Fact]
    public async Task Disable_on_an_account_WITH_a_password_still_demands_it()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("disable_2fa", arrangement.BackupCodes[0]);

        var response = await client.SendAsync(Delete(DisableRoute, new { stepUpToken = token }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("current_password_required");
    }

    [Fact]
    public async Task Disable_on_an_account_with_NO_password_succeeds_on_the_step_up_alone()
    {
        var arrangement = await factory.ArrangePasswordlessUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("disable_2fa", arrangement.BackupCodes[0]);

        var response = await client.SendAsync(Delete(DisableRoute, new { stepUpToken = token }));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Disable_on_an_account_with_NO_password_is_still_refused_without_a_step_up()
    {
        var arrangement = await factory.ArrangePasswordlessUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.SendAsync(Delete(DisableRoute, new { }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Regenerate_on_an_account_WITH_a_password_still_demands_it()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(RegenerateRoute, new { stepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("current_password_required");
    }

    [Fact]
    public async Task Regenerate_on_an_account_with_NO_password_succeeds_on_the_step_up_alone()
    {
        var arrangement = await factory.ArrangePasswordlessUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(RegenerateRoute, new { stepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Regenerate_on_an_account_with_NO_password_is_still_refused_without_a_step_up()
    {
        var arrangement = await factory.ArrangePasswordlessUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.PostAsJsonAsync(RegenerateRoute, new { });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Revoke_on_an_account_WITH_a_password_still_demands_it()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[0]);

        var response = await client.SendAsync(
            Delete(RevokeRoute(arrangement.CredentialId), new { stepUpToken = token }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("current_password_required");
    }

    [Fact]
    public async Task Revoke_on_an_account_with_NO_password_succeeds_on_the_step_up_alone()
    {
        var arrangement = await factory.ArrangePasswordlessUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("revoke_credential", arrangement.BackupCodes[0]);

        var response = await client.SendAsync(
            Delete(RevokeRoute(arrangement.CredentialId), new { stepUpToken = token }));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Revoke_on_an_account_with_NO_password_is_still_refused_without_a_step_up()
    {
        var arrangement = await factory.ArrangePasswordlessUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.SendAsync(
            Delete(RevokeRoute(arrangement.CredentialId), new { }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task The_status_endpoint_reports_whether_the_account_holds_a_password()
    {
        var withPassword = await factory.ArrangeUserWithTotpAndCodesAsync();
        using (var client = withPassword.Client)
        {
            var status = await client.GetFromJsonAsync<Reeve.Contracts.TotpStatusClientResponse>(
                "/api/users/me/2fa/status");
            status!.HasPassword.Should().BeTrue();
        }

        var withoutPassword = await factory.ArrangePasswordlessUserWithTotpAndCodesAsync();
        using (var client = withoutPassword.Client)
        {
            var status = await client.GetFromJsonAsync<Reeve.Contracts.TotpStatusClientResponse>(
                "/api/users/me/2fa/status");
            status!.HasPassword.Should().BeFalse();
        }
    }
}
