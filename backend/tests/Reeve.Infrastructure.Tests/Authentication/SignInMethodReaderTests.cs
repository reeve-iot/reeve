using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class SignInMethodReaderTests
{
    [Fact]
    public async Task A_link_whose_provider_is_no_longer_configured_is_not_a_way_in()
    {
        var f = await SignInMethodFixture.WithLinkAsync(issuer: "https://gone.example");
        await f.ConfigureProvidersAsync();

        var snapshot = await f.Sut.ReadAsync(f.UserId);

        snapshot.Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_configured_provider_under_a_disabled_OIDC_block_is_not_a_way_in()
    {
        var f = await SignInMethodFixture.WithLinkAsync(issuer: "https://idp.example");
        await f.ConfigureProvidersAsync(enabled: false, issuers: ["https://idp.example"]);

        (await f.Sut.ReadAsync(f.UserId)).Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_live_link_is_reported_with_the_issuer_and_subject_the_callback_will_compare()
    {
        var f = await SignInMethodFixture.WithLinkAsync(issuer: "https://idp.example", subject: "user-42");
        await f.ConfigureProvidersAsync(enabled: true, issuers: ["https://idp.example"]);

        (await f.Sut.ReadAsync(f.UserId)).Providers.Should().ContainSingle()
            .Which.Should().Match<UsableProviderLink>(p =>
                p.Issuer == "https://idp.example" && p.Subject == "user-42");
    }

    [Fact]
    public async Task A_link_with_no_stored_provider_name_reports_the_live_providers_name()
    {
        var f = await SignInMethodFixture.WithLinkAsync(issuer: "https://idp.example");
        await f.ConfigureProvidersAsync(enabled: true, issuers: ["https://idp.example"]);

        (await f.Sut.ReadAsync(f.UserId)).Providers.Should().ContainSingle()
            .Which.ProviderName.Should().Be("Live Provider");
    }

    [Fact]
    public async Task A_link_with_a_stored_provider_name_reports_that_name_instead()
    {
        var f = await SignInMethodFixture.WithLinkAsync(issuer: "https://idp.example", providerName: "Stored Label");
        await f.ConfigureProvidersAsync(enabled: true, issuers: ["https://idp.example"]);

        (await f.Sut.ReadAsync(f.UserId)).Providers.Should().ContainSingle()
            .Which.ProviderName.Should().Be("Stored Label");
    }

    [Fact]
    public async Task An_issuer_that_differs_only_in_case_from_the_live_provider_is_not_a_way_in()
    {
        var f = await SignInMethodFixture.WithLinkAsync(issuer: "https://IdP.example");
        await f.ConfigureProvidersAsync(enabled: true, issuers: ["https://idp.example"]);

        (await f.Sut.ReadAsync(f.UserId)).Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_password_is_reported_when_a_local_credential_exists()
    {
        var f = await SignInMethodFixture.WithPasswordAsync();

        (await f.Sut.ReadAsync(f.UserId)).HasPassword.Should().BeTrue();
    }

    [Fact]
    public async Task An_account_with_no_credential_row_reports_no_password()
    {
        var f = await SignInMethodFixture.WithLinkAsync(issuer: "https://idp.example");

        (await f.Sut.ReadAsync(f.UserId)).HasPassword.Should().BeFalse();
    }

    [Fact]
    public async Task An_authenticated_caller_whose_user_row_vanished_has_no_way_in()
    {
        var f = await SignInMethodFixture.WithPasswordAsync();
        await f.ConfigureProvidersAsync(enabled: true, issuers: ["https://idp.example"]);

        var snapshot = await f.Sut.ReadAsync(Guid.NewGuid());

        snapshot.HasPassword.Should().BeFalse();
        snapshot.Providers.Should().BeEmpty();
    }

    private sealed class SignInMethodFixture
    {
        private readonly IntegrationSettingsStore settingsStore;

        private SignInMethodFixture(IntegrationSettingsStore settingsStore, ISignInMethodReader sut, Guid userId)
        {
            this.settingsStore = settingsStore;
            Sut = sut;
            UserId = userId;
        }

        public ISignInMethodReader Sut { get; }

        public Guid UserId { get; }

        public static async Task<SignInMethodFixture> WithLinkAsync(string issuer, string subject = "subject-1", string? providerName = null)
        {
            var (dbContext, store, userId) = await ArrangeAsync();

            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                Guid.NewGuid(), userId, issuer, subject, providerName, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();

            return new SignInMethodFixture(store, new SignInMethodReader(dbContext, new Reeve.Tests.Shared.OidcConfigFromStore(store)), userId);
        }

        public static async Task<SignInMethodFixture> WithPasswordAsync()
        {
            var (dbContext, store, userId) = await ArrangeAsync();

            dbContext.LocalCredentials.Add(new LocalCredential(
                userId, "v1.600000.AAAA.BBBB", false, false, DateTimeOffset.UtcNow, null));
            await dbContext.SaveChangesAsync();

            return new SignInMethodFixture(store, new SignInMethodReader(dbContext, new Reeve.Tests.Shared.OidcConfigFromStore(store)), userId);
        }

        public async Task ConfigureProvidersAsync(bool enabled = true, params string[] issuers)
        {
            var providers = issuers
                .Select(issuer => new OidcProviderConfigurationRequest(
                    Id: Guid.NewGuid(),
                    Name: "Live Provider",
                    Issuer: issuer,
                    MetadataAddress: null,
                    AuthorizationEndpoint: $"{issuer}/authorize",
                    TokenEndpoint: $"{issuer}/token",
                    ClientId: "reeve",
                    ClientSecret: "client-secret",
                    Scope: "openid profile email",
                    CallbackPath: "/oidc/callback",
                    AutoProvisionUsers: false,
                    UseIdpRoles: false,
                    RolesClaimName: null))
                .ToArray();

            await settingsStore.SaveOidcAsync(
                new UpdateOidcSettingsRequest(enabled, false, providers), DateTimeOffset.UtcNow);
        }

        private static async Task<(ReeveDbContext DbContext, IntegrationSettingsStore Store, Guid UserId)> ArrangeAsync()
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;
            var dbContext = new ReeveDbContext(options);

            var userId = Guid.NewGuid();
            dbContext.Users.Add(new User(userId, "sign-in-methods", "Sign In Methods", "sim@test.local", UserStatus.Active, false));
            await dbContext.SaveChangesAsync();

            var store = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                dbContext, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

            return (dbContext, store, userId);
        }
    }
}
