using System.Net;
using AwesomeAssertions;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class TwoFactorDisableStepUpTests : IDisposable
{
    private const string Route = "api/users/me/2fa";
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public TwoFactorDisableStepUpTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    [Fact]
    public async Task Disable_is_refused_without_a_step_up_token()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.SendAsync(Delete(Route, new { currentPassword = Password }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Disable_is_refused_with_a_token_minted_for_another_purpose()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.SendAsync(
            Delete(Route, new { currentPassword = Password, stepUpToken = token }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Disable_succeeds_with_a_matching_token_and_the_token_is_then_spent()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("disable_2fa", arrangement.BackupCodes[0]);

        var first = await client.SendAsync(
            Delete(Route, new { currentPassword = Password, stepUpToken = token }));
        first.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var replay = await client.SendAsync(
            Delete(Route, new { currentPassword = Password, stepUpToken = token }));
        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await replay.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task A_wrong_password_does_not_burn_the_step_up_token()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("disable_2fa", arrangement.BackupCodes[0]);

        var wrong = await client.SendAsync(
            Delete(Route, new { currentPassword = "not-the-password", stepUpToken = token }));
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var retry = await client.SendAsync(
            Delete(Route, new { currentPassword = Password, stepUpToken = token }));
        retry.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Without_a_token_the_password_is_never_evaluated()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var withCorrect = await client.SendAsync(Delete(Route, new { currentPassword = Password }));
        var withWrong = await client.SendAsync(Delete(Route, new { currentPassword = "not-the-password" }));

        withCorrect.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        withWrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await withCorrect.ReadDetailAsync()).Should().Be("step_up_required");
        (await withWrong.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task A_token_minted_by_another_user_cannot_disable_this_account()
    {
        var stranger = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var strangerClient = stranger.Client;
        var strangersToken = await strangerClient.MintStepUpTokenAsync("disable_2fa", stranger.BackupCodes[0]);

        var victim = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var victimClient = victim.Client;

        var response = await victimClient.SendAsync(
            Delete(Route, new { currentPassword = Password, stepUpToken = strangersToken }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }
}
