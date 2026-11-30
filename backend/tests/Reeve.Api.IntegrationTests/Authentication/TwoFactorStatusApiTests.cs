using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class TwoFactorStatusApiTests : IDisposable
{
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public TwoFactorStatusApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    [Fact]
    public async Task The_status_of_a_passkey_only_account_says_two_factor_is_on()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;

        var response = await client.GetAsync("/api/users/me/2fa/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("twoFactorEnabled").GetBoolean().Should().BeTrue();
        body.GetProperty("activePasskeys").GetInt32().Should().Be(1);
        body.GetProperty("confirmed").GetBoolean().Should().BeFalse(
            "confirmed is the TOTP enrolment and stays that — the account-wide claim moved to twoFactorEnabled");
    }

    [Fact]
    public async Task The_status_agrees_with_what_logging_in_actually_does()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;

        var login = await LoginAsync(arrangement.UserName);
        login.Requires2Fa.Should().BeTrue("the login gate demands a factor from a passkey holder");

        var body = await (await client.GetAsync("/api/users/me/2fa/status"))
            .Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("twoFactorEnabled").GetBoolean().Should().Be(login.Requires2Fa);
    }

    [Fact]
    public async Task A_TOTP_only_account_is_told_the_same_thing_it_was_told_before()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var body = await (await client.GetAsync("/api/users/me/2fa/status"))
            .Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("twoFactorEnabled").GetBoolean().Should().BeTrue();
        body.GetProperty("confirmed").GetBoolean().Should().BeTrue();
        body.GetProperty("enrolled").GetBoolean().Should().BeTrue();
        body.GetProperty("activePasskeys").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task An_account_with_no_second_factor_is_still_told_its_password_signs_it_in()
    {
        var userName = $"status-bare-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, Reeve.Infrastructure.Persistence.SeedData.SeedIds.HouseholdMemberRoleId, Password);
        TestAuthHandler.UserId = userId;
        using var client = factory.CreateClient();

        var body = await (await client.GetAsync("/api/users/me/2fa/status"))
            .Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("twoFactorEnabled").GetBoolean().Should().BeFalse();
        body.GetProperty("activePasskeys").GetInt32().Should().Be(0);
    }

    private async Task<LoginClientResponse> LoginAsync(string userName)
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        using var anonymous = factory.CreateClient();
        var response = await anonymous.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, Password) { BindingVerifier = verifier });
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<LoginClientResponse>();
        result.Should().NotBeNull();
        return result!;
    }
}
