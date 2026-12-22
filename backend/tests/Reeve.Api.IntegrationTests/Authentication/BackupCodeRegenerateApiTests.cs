using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class BackupCodeRegenerateApiTests : IDisposable
{
    private const string Route = "/api/users/me/2fa/backup-codes/regenerate";
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public BackupCodeRegenerateApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    [Fact]
    public async Task Regenerate_is_refused_without_a_step_up_token()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");

        var probe = await factory.RedeemBackupCodeAsync(arrangement.UserId, arrangement.BackupCodes[0]);
        probe.Should().BeTrue("a refused regeneration must leave the existing set redeemable");
    }

    [Fact]
    public async Task Regenerate_is_refused_with_a_token_minted_for_another_purpose()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync("disable_2fa", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task A_token_minted_by_another_user_cannot_regenerate_this_account()
    {
        var stranger = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var strangerClient = stranger.Client;
        var strangersToken = await strangerClient.MintStepUpTokenAsync(
            "regenerate_backup_codes", stranger.BackupCodes[0]);

        var victim = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var victimClient = victim.Client;

        var response = await victimClient.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = strangersToken });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task The_step_up_token_is_redeemed_before_the_password_is_examined()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var wrongPassword = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest("not-the-password"));
        var rightPassword = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password));

        wrongPassword.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await wrongPassword.ReadDetailAsync()).Should().Be("step_up_required");
        rightPassword.StatusCode.Should().Be(wrongPassword.StatusCode,
            "a caller without a step-up token must learn nothing about password validity");
    }

    [Fact]
    public async Task Regenerate_returns_ten_codes_and_the_previous_ones_stop_redeeming()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync(
            "regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await response.Content.ReadFromJsonAsync<BackupCodeRegenerateResponse>())!;
        body.BackupCodes.Should().HaveCount(10);
        body.BackupCodes.Should().OnlyHaveUniqueItems();
        body.BackupCodes.Should().NotIntersectWith(arrangement.BackupCodes);

        (await factory.RedeemBackupCodeAsync(arrangement.UserId, arrangement.BackupCodes[1]))
            .Should().BeFalse("regeneration invalidates the previous sheet — that is the point of it");
        (await factory.RedeemBackupCodeAsync(arrangement.UserId, body.BackupCodes[0]))
            .Should().BeTrue("the sheet just returned must actually redeem");
    }

    [Fact]
    public async Task The_step_up_token_is_spent_by_one_regeneration()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync(
            "regenerate_backup_codes", arrangement.BackupCodes[0]);

        var first = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        var replay = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });
        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await replay.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Regenerate_serves_a_passkey_only_account()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync(
            "regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await response.Content.ReadFromJsonAsync<BackupCodeRegenerateResponse>())!;
        body.BackupCodes.Should().HaveCount(10);
    }

    [Fact]
    public async Task Regenerate_with_a_wrong_password_is_401_and_the_token_survives_the_typo()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync(
            "regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest("not-the-password") { StepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await factory.RedeemBackupCodeAsync(arrangement.UserId, arrangement.BackupCodes[1]))
            .Should().BeTrue("a refused regeneration must not have replaced anything");

        var retry = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Regenerate_with_no_password_is_refused_and_the_token_survives()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync(
            "regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(string.Empty) { StepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("current_password_required");

        var retry = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });
        retry.StatusCode.Should().Be(HttpStatusCode.OK,
            "a client that simply forgot the field must not have to prove a factor twice");
    }

    [Fact]
    public async Task Regenerate_on_an_account_with_no_confirmed_factor_is_a_clean_400_not_a_500()
    {
        var userName = $"regen-nofactor-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, Password);
        var codes = await factory.MintBackupCodesAsync(userId);

        TestAuthHandler.UserId = userId;
        using var client = factory.CreateClient();
        var token = await client.MintStepUpTokenAsync("regenerate_backup_codes", codes[0]);

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.ReadDetailAsync()).Should().Be("no_confirmed_factor");

        (await factory.RedeemAsync(token, userId, StepUpPurpose.RegenerateBackupCodes)).Should().BeTrue(
            "a refusal unrelated to the factor must leave the step-up token redeemable");
    }

    [Fact]
    public async Task The_returned_codes_never_reach_the_audit_trail()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var token = await client.MintStepUpTokenAsync(
            "regenerate_backup_codes", arrangement.BackupCodes[0]);

        var response = await client.PostAsJsonAsync(
            Route, new BackupCodeRegenerateRequest(Password) { StepUpToken = token });
        var body = (await response.Content.ReadFromJsonAsync<BackupCodeRegenerateResponse>())!;

        var audit = await factory.ReadAuditMetadataAsync(arrangement.UserId);
        audit.Should().NotBeEmpty("the regeneration must be audited at all");
        foreach (var code in body.BackupCodes)
        {
            audit.Should().NotContain(code, "no raw code may reach the audit trail");
            audit.Should().NotContain(code.Replace("-", string.Empty, StringComparison.Ordinal),
                "nor its normalised form");
        }
    }
}

internal static class BackupCodeRegenerateProbes
{
    internal static async Task<bool> RedeemBackupCodeAsync(
        this ReeveApiFactory factory, Guid userId, string rawCode)
    {
        using var scope = factory.Services.CreateScope();
        var backupCodes = scope.ServiceProvider.GetRequiredService<IBackupCodeService>();
        return await backupCodes.TryConsumeAsync(userId, rawCode);
    }

    internal static async Task<string> ReadAuditMetadataAsync(
        this ReeveApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rows = await dbContext.AuditEntries
            .AsNoTracking()
            .Where(e => e.UserId == userId)
            .ToListAsync();
        return string.Join("\n", rows.Select(r => $"{r.EventType} {r.MetadataJson}"));
    }
}
