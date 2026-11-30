using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Administration;

[Collection("IntegrationTests")]
public sealed class SignInMethodInvariantApiTests : IDisposable
{
    private const string LiveIssuer = "https://auth.example.com/application/o/reeve/";
    private const string SecondLiveIssuer = "https://second.example.com/application/o/reeve/";

    private const string RetiredIssuer = "https://retired.example.com/application/o/reeve/";

    private const string SecondRetiredIssuer = "https://also-retired.example.com/application/o/reeve/";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public SignInMethodInvariantApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task Unlinking_the_last_identity_of_a_passwordless_account_is_refused()
    {
        var (userId, linkId) = await ArrangePasswordlessUserWithOneLiveLinkAsync();

        var response = await client.DeleteAsync($"/api/admin/users/{userId}/external-identities/{linkId}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("would_leave_no_sign_in_method");
    }

    [Fact]
    public async Task The_refusal_names_the_order_to_do_things_in()
    {
        var (userId, linkId) = await ArrangePasswordlessUserWithOneLiveLinkAsync();

        var response = await client.DeleteAsync($"/api/admin/users/{userId}/external-identities/{linkId}");

        (await response.Content.ReadAsStringAsync())
            .Should().Contain("Set a password on this account first, then unlink.");
    }

    [Fact]
    public async Task The_refusal_leaves_the_link_in_place()
    {
        var (userId, linkId) = await ArrangePasswordlessUserWithOneLiveLinkAsync();

        await client.DeleteAsync($"/api/admin/users/{userId}/external-identities/{linkId}");

        var user = await GetUserAsync(userId);
        user.ExternalIdentityLinks.Should().ContainSingle(link => link.Id == linkId);
    }

    [Fact]
    public async Task The_same_unlink_succeeds_once_a_password_exists()
    {
        var (userId, linkId) = await ArrangePasswordlessUserWithOneLiveLinkAsync();
        await AdminSetsPasswordAsync(userId);

        var response = await client.DeleteAsync($"/api/admin/users/{userId}/external-identities/{linkId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unlinking_one_of_two_links_is_untouched()
    {
        var (userId, firstLinkId, _) = await ArrangePasswordlessUserWithTwoLiveLinksAsync();

        var response = await client.DeleteAsync($"/api/admin/users/{userId}/external-identities/{firstLinkId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unlinking_a_DEAD_link_is_allowed_even_though_it_is_the_only_row()
    {
        var (userId, linkId) = await ArrangePasswordlessUserWithOneDeadLinkAsync();

        var response = await client.DeleteAsync($"/api/admin/users/{userId}/external-identities/{linkId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Unlinking_one_of_two_DEAD_links_audits_that_no_way_in_survives()
    {
        var (userId, firstLinkId, _) = await ArrangePasswordlessUserWithTwoDeadLinksAsync();

        var response = await client.DeleteAsync($"/api/admin/users/{userId}/external-identities/{firstLinkId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var metadata = await ReadUnlinkAuditMetadataAsync();
        metadata.RootElement.GetProperty("leftWithoutSignInMethod").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_account_cannot_be_created_with_neither_a_password_nor_a_link()
    {
        await SignInAsAdminAsync();

        var response = await client.PostAsJsonAsync("/api/admin/users", new
        {
            userName = "ghost",
            displayName = "Ghost",
            status = "Active",
            password = (string?)null,
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("would_leave_no_sign_in_method");
    }

    [Fact]
    public async Task Creating_with_a_password_is_untouched()
    {
        await SignInAsAdminAsync();

        var response = await client.PostAsJsonAsync("/api/admin/users", new
        {
            userName = "alex",
            displayName = "Alex",
            status = "Active",
            password = "hunter2-long-enough",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_refusal_says_what_to_supply()
    {
        await SignInAsAdminAsync();

        var response = await client.PostAsJsonAsync("/api/admin/users", new
        {
            userName = "ghost2",
            displayName = "Ghost",
            status = "Active",
            password = (string?)null,
        });

        (await response.Content.ReadAsStringAsync())
            .Should().Contain("Give the account a password. An identity link can be added afterwards.");
    }

    [Fact]
    public async Task A_refused_creation_leaves_no_user_behind()
    {
        await SignInAsAdminAsync();

        var response = await client.PostAsJsonAsync("/api/admin/users", new
        {
            userName = "ghost3",
            displayName = "Ghost",
            status = "Active",
            password = (string?)null,
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var users = await client.GetFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>("/api/admin/users")
            ?? throw new InvalidOperationException("The admin users response was null.");
        users.Should().NotContain(user => user.UserName == "ghost3");
    }

    [Fact]
    public async Task The_sign_in_methods_view_reports_a_live_link()
    {
        var (userId, linkId) = await ArrangePasswordlessUserWithOneLiveLinkAsync();

        var methods = await GetSignInMethodsAsync(userId);

        methods.HasPassword.Should().BeFalse();
        methods.UsableLinks.Should().ContainSingle().Which.LinkId.Should().Be(linkId);
    }

    [Fact]
    public async Task The_sign_in_methods_view_omits_a_DEAD_link()
    {
        var (userId, linkId) = await ArrangePasswordlessUserWithOneDeadLinkAsync();

        var user = await GetUserAsync(userId);
        user.ExternalIdentityLinks.Should().ContainSingle(link => link.Id == linkId,
            "the dead link must still be a ROW, otherwise this test proves nothing about the difference");

        var methods = await GetSignInMethodsAsync(userId);

        methods.HasPassword.Should().BeFalse();
        methods.UsableLinks.Should().BeEmpty();
    }

    [Fact]
    public async Task The_sign_in_methods_view_refuses_a_caller_who_cannot_manage_the_target()
    {
        var target = await factory.CreateUserAsync($"peer-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var actor = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = actor;

        var response = await client.GetAsync($"/api/admin/users/{target}/sign-in-methods");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<AdminSignInMethodsResponse> GetSignInMethodsAsync(Guid userId)
    {
        return await client.GetFromJsonAsync<AdminSignInMethodsResponse>($"/api/admin/users/{userId}/sign-in-methods")
            ?? throw new InvalidOperationException("The sign-in methods response was null.");
    }

    private async Task SignInAsAdminAsync()
    {
        var adminId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
    }

    private async Task ConfigureOidcAsync(params string[] issuers)
    {
        var adminId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var providers = issuers
            .Select((issuer, index) => new OidcProviderConfigurationRequest(
                Guid.NewGuid(),
                $"Provider {index + 1}",
                issuer,
                $"{issuer}.well-known/openid-configuration",
                "https://auth.example.com/application/o/authorize/",
                "https://auth.example.com/application/o/token/",
                "reeve-client",
                "super-secret",
                "openid profile email",
                "/api/auth/oidc/callback",
                true,
                false,
                null))
            .ToArray();

        var response = await client.PutAsJsonAsync("/api/integrations/oidc", new UpdateOidcSettingsRequest(true, false, providers));
        response.EnsureSuccessStatusCode();
    }

    private async Task<Guid> AddLinkAsync(Guid userId, string issuer, string subject)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
        var linkId = Guid.NewGuid();
        dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(linkId, userId, issuer, subject, "Provider 1", clock.UtcNow));
        await dbContext.SaveChangesAsync();
        return linkId;
    }

    private async Task<(Guid UserId, Guid LinkId)> ArrangePasswordlessUserWithOneLiveLinkAsync()
    {
        await ConfigureOidcAsync(LiveIssuer);
        var userId = await factory.CreateUserAsync($"member-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var linkId = await AddLinkAsync(userId, LiveIssuer, "subject-1");
        return (userId, linkId);
    }

    private async Task<(Guid UserId, Guid FirstLinkId, Guid SecondLinkId)> ArrangePasswordlessUserWithTwoLiveLinksAsync()
    {
        await ConfigureOidcAsync(LiveIssuer, SecondLiveIssuer);
        var userId = await factory.CreateUserAsync($"member-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var firstLinkId = await AddLinkAsync(userId, LiveIssuer, "subject-1");
        var secondLinkId = await AddLinkAsync(userId, SecondLiveIssuer, "subject-2");
        return (userId, firstLinkId, secondLinkId);
    }

    private async Task<(Guid UserId, Guid LinkId)> ArrangePasswordlessUserWithOneDeadLinkAsync()
    {
        await ConfigureOidcAsync(LiveIssuer);
        var advertised = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>("/api/auth/oidc/providers");
        advertised.Should().ContainSingle("OIDC must be live for this test to exercise issuer mismatch rather than a disabled block");

        var userId = await factory.CreateUserAsync($"member-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var linkId = await AddLinkAsync(userId, RetiredIssuer, "subject-1");
        return (userId, linkId);
    }

    private async Task<(Guid UserId, Guid FirstLinkId, Guid SecondLinkId)> ArrangePasswordlessUserWithTwoDeadLinksAsync()
    {
        await ConfigureOidcAsync(LiveIssuer);
        var advertised = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>("/api/auth/oidc/providers");
        advertised.Should().ContainSingle("OIDC must be live for this test to exercise issuer mismatch rather than a disabled block");

        var userId = await factory.CreateUserAsync($"member-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        var firstLinkId = await AddLinkAsync(userId, RetiredIssuer, "subject-1");
        var secondLinkId = await AddLinkAsync(userId, SecondRetiredIssuer, "subject-2");
        return (userId, firstLinkId, secondLinkId);
    }

    private async Task<JsonDocument> ReadUnlinkAuditMetadataAsync()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await dbContext.AuditEntries
            .AsNoTracking()
            .SingleAsync(audit => audit.EventType == "auth.oidc.admin-unlinked");
        return JsonDocument.Parse(entry.MetadataJson ?? throw new InvalidOperationException("The unlink audit entry carried no metadata."));
    }

    private async Task AdminSetsPasswordAsync(Guid userId)
    {
        var user = await GetUserAsync(userId);

        var response = await client.PutAsJsonAsync(
            $"/api/admin/users/{userId}",
            new UpdateAdminUserRequest(user.DisplayName, user.Email, user.Status, "Temporary-One-Long-Enough"));
        response.EnsureSuccessStatusCode();
    }

    private async Task<AdminUserResponse> GetUserAsync(Guid userId)
    {
        var users = await client.GetFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>("/api/admin/users")
            ?? throw new InvalidOperationException("The admin users response was null.");
        return users.Single(user => user.Id == userId);
    }
}
