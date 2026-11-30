using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class ManagedOidcReaderTests
{
    private const string Issuer = "https://idp.example/realm";

    private static OidcProviderConfig Declared(string secret = "declared-secret") => new(
        Guid.NewGuid(), "declared", Issuer, Issuer + "/.well-known/openid-configuration", Issuer + "/authorize", Issuer + "/token",
        "reeve", secret, "openid", "/oidc/callback", true, true, "roles", false, false);

    private static IFeatureConfig<OidcConfig> Feature(bool managed, OidcConfig? config)
    {
        var feature = Substitute.For<IFeatureConfig<OidcConfig>>();
        feature.IsManaged.Returns(managed);
        feature.TryGet().Returns(config);
        return feature;
    }

    private static OidcSettingsReader ReaderOver(ReeveDbContext db, IFeatureConfig<OidcConfig> feature, ManagedOidcLocalLogin localLogin) =>
        new(Substitute.For<Reeve.Cluster.IClusterGenerations>(), Substitute.For<Reeve.Cluster.IClusterScopeAccessor>(),
            IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance),
            feature, localLogin);

    private static Task StoreAsync(ReeveDbContext db, string name) =>
        IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance)
            .SaveOidcAsync(new UpdateOidcSettingsRequest(true, false,
            [
                new OidcProviderConfigurationRequest(Guid.NewGuid(), name, "https://stored.example/", null, "https://stored.example/authorize",
                    "https://stored.example/token", "stored-client", "stored-secret", "openid", "/callback", true, false, null),
            ]), DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_managed_feature_signs_in_through_the_declared_provider_and_its_secret_whatever_the_database_holds()
    {
        using var db = TestDbContextFactory.Create(nameof(A_managed_feature_signs_in_through_the_declared_provider_and_its_secret_whatever_the_database_holds));
        await StoreAsync(db, "stored");
        var declared = Declared();

        var read = await ReaderOver(db, Feature(true, new OidcConfig(true, false, [declared])), new ManagedOidcLocalLogin()).ReadAsync();

        read.Providers.Should().ContainSingle().Which.Should().Be(declared);
        read.Providers.Single().ClientSecret.Should().Be("declared-secret");
    }

    [Fact]
    public async Task A_feature_that_is_not_managed_reads_the_stored_settings()
    {
        using var db = TestDbContextFactory.Create(nameof(A_feature_that_is_not_managed_reads_the_stored_settings));
        await StoreAsync(db, "stored");

        var read = await ReaderOver(db, Feature(false, null), new ManagedOidcLocalLogin()).ReadAsync();

        read.Providers.Should().ContainSingle().Which.Name.Should().Be("stored");
        read.Providers.Single().ClientSecret.Should().Be("stored-secret");
    }

    [Fact]
    public async Task Local_login_stays_enabled_until_the_rule_has_been_evaluated_for_the_very_snapshot()
    {
        using var db = TestDbContextFactory.Create(nameof(Local_login_stays_enabled_until_the_rule_has_been_evaluated_for_the_very_snapshot));
        var config = new OidcConfig(true, true, [Declared()]);
        var localLogin = new ManagedOidcLocalLogin();
        var reader = ReaderOver(db, Feature(true, config), localLogin);

        (await reader.ReadAsync()).DisableLocalLogin.Should().BeFalse("no verdict exists yet");

        localLogin.Record(config, true);
        (await reader.ReadAsync()).DisableLocalLogin.Should().BeTrue();

        localLogin.Record(config with { Enabled = true }, true);
        (await reader.ReadAsync()).DisableLocalLogin.Should().BeFalse("a verdict for another snapshot does not apply");
    }

    private static (ManagedOidcLocalLoginMonitor Monitor, ManagedOidcLocalLogin LocalLogin, ManagedConfigurationReporter Reporter) MonitorOver(
        ReeveDbContext db, OidcConfig config)
    {
        var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var localLogin = new ManagedOidcLocalLogin();
        var reporter = new ManagedConfigurationReporter(TimeProvider.System);
        return (new ManagedOidcLocalLoginMonitor(services.GetRequiredService<IServiceScopeFactory>(), Feature(true, config), localLogin, reporter,
            TimeProvider.System, NullLogger<ManagedOidcLocalLoginMonitor>.Instance), localLogin, reporter);
    }

    [Fact]
    public async Task Disabling_local_login_is_held_back_and_alerted_while_no_administrator_has_a_linked_identity_and_applies_once_one_has()
    {
        using var db = TestDbContextFactory.Create(nameof(Disabling_local_login_is_held_back_and_alerted_while_no_administrator_has_a_linked_identity_and_applies_once_one_has));
        var config = new OidcConfig(true, true, [Declared()]);
        var (monitor, localLogin, reporter) = MonitorOver(db, config);
        var member = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, true);
        db.Users.Add(member);
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), member.Id, Issuer, "sub-1", "Provider", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        await monitor.EvaluateAsync(CancellationToken.None);

        localLogin.Effective(config).DisableLocalLogin.Should().BeFalse("only a non-administrator is linked");
        reporter.Open.Should().ContainSingle().Which.Feature.Should().Be(ManagedOidcLocalLogin.AlertFeature);
        reporter.Open.Single().Reason.Should().NotContain("declared-secret");

        var admin = new User(Guid.NewGuid(), "admin", "Admin", "admin@example.com", UserStatus.Active, true);
        db.Users.Add(admin);
        db.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, DateTimeOffset.UtcNow));
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), admin.Id, Issuer, "sub-2", "Provider", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        await monitor.EvaluateAsync(CancellationToken.None);

        localLogin.Effective(config).DisableLocalLogin.Should().BeTrue();
        reporter.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task An_administrator_linked_to_another_issuer_does_not_satisfy_the_rule()
    {
        using var db = TestDbContextFactory.Create(nameof(An_administrator_linked_to_another_issuer_does_not_satisfy_the_rule));
        var config = new OidcConfig(true, true, [Declared()]);
        var (monitor, localLogin, reporter) = MonitorOver(db, config);
        var admin = new User(Guid.NewGuid(), "admin", "Admin", "admin@example.com", UserStatus.Active, true);
        db.Users.Add(admin);
        db.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, DateTimeOffset.UtcNow));
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), admin.Id, "https://other.example/", "sub-3", "Other", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        await monitor.EvaluateAsync(CancellationToken.None);

        localLogin.Effective(config).DisableLocalLogin.Should().BeFalse();
        reporter.Open.Should().ContainSingle();
    }

    [Fact]
    public async Task A_section_that_keeps_local_login_raises_no_alert()
    {
        using var db = TestDbContextFactory.Create(nameof(A_section_that_keeps_local_login_raises_no_alert));
        var config = new OidcConfig(true, false, [Declared()]);
        var (monitor, _, reporter) = MonitorOver(db, config);

        await monitor.EvaluateAsync(CancellationToken.None);

        reporter.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task The_monitor_evaluates_the_announced_snapshot_even_though_the_feature_publishes_it_only_after_the_announcement()
    {
        using var db = TestDbContextFactory.Create(nameof(The_monitor_evaluates_the_announced_snapshot_even_though_the_feature_publishes_it_only_after_the_announcement));
        var older = new OidcConfig(true, false, [Declared()]);
        var newer = older with { DisableLocalLogin = true };
        var published = older;
        var feature = Substitute.For<IFeatureConfig<OidcConfig>>();
        feature.TryGet().Returns(_ => published);
        var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var localLogin = new ManagedOidcLocalLogin();
        var reporter = new ManagedConfigurationReporter(TimeProvider.System);
        using var monitor = new ManagedOidcLocalLoginMonitor(services.GetRequiredService<IServiceScopeFactory>(), feature, localLogin,
            reporter, TimeProvider.System, NullLogger<ManagedOidcLocalLoginMonitor>.Instance);

        await monitor.StartAsync(CancellationToken.None);
        await Task.Run(async () =>
        {
            while (!localLogin.Holds(older)) await Task.Yield();
        }).WaitAsync(TimeSpan.FromSeconds(10));

        localLogin.Changed(newer);
        published = newer;
        await Task.Run(async () =>
        {
            while (reporter.Open.Count == 0) await Task.Yield();
        }).WaitAsync(TimeSpan.FromSeconds(10));
        await monitor.StopAsync(CancellationToken.None);

        reporter.Open.Should().ContainSingle().Which.Feature.Should().Be(ManagedOidcLocalLogin.AlertFeature, "the newer snapshot was evaluated at once");
    }

    [Fact]
    public async Task An_administrator_and_a_linked_user_who_are_two_different_people_do_not_satisfy_the_rule()
    {
        using var db = TestDbContextFactory.Create(nameof(An_administrator_and_a_linked_user_who_are_two_different_people_do_not_satisfy_the_rule));
        var config = new OidcConfig(true, true, [Declared()]);
        var (monitor, localLogin, reporter) = MonitorOver(db, config);
        var admin = new User(Guid.NewGuid(), "admin", "Admin", "admin@example.com", UserStatus.Active, false);
        var member = new User(Guid.NewGuid(), "member", "Member", "member@example.com", UserStatus.Active, false);
        db.Users.AddRange(admin, member);
        db.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, DateTimeOffset.UtcNow));
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), member.Id, Issuer, "sub-4", "Provider", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        await monitor.EvaluateAsync(CancellationToken.None);

        localLogin.Effective(config).DisableLocalLogin.Should().BeFalse();
        reporter.Open.Should().ContainSingle();
    }

    [Fact]
    public async Task An_administrator_among_other_roles_with_several_links_satisfies_the_rule()
    {
        using var db = TestDbContextFactory.Create(nameof(An_administrator_among_other_roles_with_several_links_satisfies_the_rule));
        var config = new OidcConfig(true, true, [Declared()]);
        var (monitor, localLogin, reporter) = MonitorOver(db, config);
        var admin = new User(Guid.NewGuid(), "admin", "Admin", "admin@example.com", UserStatus.Active, false);
        var other = new Role(Guid.NewGuid(), "viewers", "Viewers", false);
        db.Roles.Add(other);
        db.Users.Add(admin);
        db.UserRoles.Add(new UserRole(admin.Id, other.Id, DateTimeOffset.UtcNow));
        db.UserRoles.Add(new UserRole(admin.Id, SeedIds.AdministratorRoleId, DateTimeOffset.UtcNow));
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), admin.Id, "https://other.example/", "sub-5", "Other", DateTimeOffset.UtcNow));
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), admin.Id, Issuer, "sub-6", "Provider", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        await monitor.EvaluateAsync(CancellationToken.None);

        localLogin.Effective(config).DisableLocalLogin.Should().BeTrue();
        reporter.Open.Should().BeEmpty();
    }
}
