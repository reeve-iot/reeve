using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class ManagedOidcValidationTests
{
    private static ManagedOidcProviderOptions Provider(Action<ManagedOidcProviderOptions>? tweak = null)
    {
        var provider = new ManagedOidcProviderOptions
        {
            Id = Guid.NewGuid().ToString(),
            Name = "idp",
            Issuer = "https://idp.example",
            AuthorizationEndpoint = "https://idp.example/authorize",
            TokenEndpoint = "https://idp.example/token",
            ClientId = "reeve",
            ClientSecret = "client-secret",
        };
        tweak?.Invoke(provider);
        return provider;
    }

    private static IReadOnlyList<string> Problems(Action<ManagedOidcProviderOptions> tweak) =>
        ManagedOidc.Validate(new ManagedOidcOptions { Enabled = true, Providers = [Provider(tweak)] });

    public static TheoryData<string> RequiredFieldNames => ["Name", "AuthorizationEndpoint", "TokenEndpoint", "ClientId"];

    public static TheoryData<string> OptionalFieldNames => ["MetadataAddress", "Scope", "CallbackPath", "RolesClaimName"];

    public static TheoryData<string, int> RequiredFields => new()
    {
        { "Name", 200 },
        { "AuthorizationEndpoint", 2048 },
        { "TokenEndpoint", 2048 },
        { "ClientId", 256 },
    };

    public static TheoryData<string, int> OptionalFields => new()
    {
        { "MetadataAddress", 2048 },
        { "Scope", 256 },
        { "CallbackPath", 2048 },
        { "RolesClaimName", 256 },
    };

    private static readonly Dictionary<string, Action<ManagedOidcProviderOptions, string?>> Setters = new()
    {
        ["Name"] = (provider, value) => provider.Name = value,
        ["AuthorizationEndpoint"] = (provider, value) => provider.AuthorizationEndpoint = value,
        ["TokenEndpoint"] = (provider, value) => provider.TokenEndpoint = value,
        ["ClientId"] = (provider, value) => provider.ClientId = value,
        ["MetadataAddress"] = (provider, value) => provider.MetadataAddress = value,
        ["Scope"] = (provider, value) => provider.Scope = value,
        ["CallbackPath"] = (provider, value) => provider.CallbackPath = value,
        ["RolesClaimName"] = (provider, value) => provider.RolesClaimName = value,
    };

    private static Action<ManagedOidcProviderOptions> Set(string field, string? value) => provider => Setters[field](provider, value);

    [Fact]
    public void A_complete_provider_is_accepted_over_http_or_https()
    {
        Problems(_ => { }).Should().BeEmpty();
        Problems(provider => provider.Issuer = "http://idp.example").Should().BeEmpty();
    }

    [Fact]
    public void An_issuer_may_be_exactly_the_longest_url_and_no_longer()
    {
        Problems(provider => provider.Issuer = "https://idp.example/" + new string('a', 2048 - 20)).Should().BeEmpty();

        Problems(provider => provider.Issuer = "https://idp.example/" + new string('a', 2049 - 20))
            .Should().ContainSingle().Which.Should().StartWith("Providers:0:Issuer");
    }

    [Theory]
    [MemberData(nameof(RequiredFieldNames))]
    public void A_required_field_that_is_empty_is_refused_by_name(string field)
    {
        Problems(Set(field, null)).Should().ContainSingle().Which.Should().StartWith($"Providers:0:{field}");
        Problems(Set(field, "   ")).Should().ContainSingle().Which.Should().StartWith($"Providers:0:{field}");
    }

    [Theory]
    [MemberData(nameof(RequiredFields))]
    public void A_required_field_may_be_exactly_its_longest_length_and_no_longer(string field, int max)
    {
        Problems(Set(field, new string('a', max))).Should().BeEmpty();

        Problems(Set(field, new string('a', max + 1)))
            .Should().ContainSingle().Which.Should().StartWith($"Providers:0:{field}");
    }

    [Theory]
    [MemberData(nameof(RequiredFieldNames))]
    public void A_required_field_with_a_control_character_is_refused(string field)
    {
        Problems(Set(field, "ab\u0007cd")).Should().ContainSingle().Which.Should().StartWith($"Providers:0:{field}");
        Problems(Set(field, "abcd")).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(OptionalFieldNames))]
    public void An_optional_field_may_be_absent_or_blank(string field)
    {
        Problems(Set(field, null)).Should().BeEmpty();
        Problems(Set(field, "  ")).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(OptionalFields))]
    public void An_optional_field_may_be_exactly_its_longest_length_and_no_longer(string field, int max)
    {
        Problems(Set(field, new string('a', max))).Should().BeEmpty();

        Problems(Set(field, new string('a', max + 1)))
            .Should().ContainSingle().Which.Should().StartWith($"Providers:0:{field}");
    }

    [Theory]
    [MemberData(nameof(OptionalFieldNames))]
    public void An_optional_field_with_a_control_character_is_refused(string field)
    {
        Problems(Set(field, "ab\u0007cd")).Should().ContainSingle().Which.Should().StartWith($"Providers:0:{field}");
    }

    [Fact]
    public void A_client_secret_may_be_exactly_the_longest_length_and_no_longer()
    {
        Problems(provider => provider.ClientSecret = new string('s', 512)).Should().BeEmpty();

        Problems(provider => provider.ClientSecret = new string('s', 513))
            .Should().ContainSingle().Which.Should().StartWith("Providers:0:ClientSecret");
    }

    [Fact]
    public void A_client_secret_that_is_blank_is_refused()
    {
        var problems = Problems(provider => provider.ClientSecret = "  ");

        problems.Should().ContainSingle().Which.Should().StartWith("Providers:0:ClientSecret");
    }

    [Fact]
    public void A_refused_secret_source_is_reported_instead_of_a_missing_secret()
    {
        var problems = Problems(provider =>
        {
            provider.ClientSecret = null;
            provider.ClientSecretRefusal = "Providers:0:ClientSecret is read at start; restart to apply";
        });

        problems.Should().Equal("Providers:0:ClientSecret is read at start; restart to apply");
    }

    [Fact]
    public void Local_login_may_stay_on_with_oidc_off_or_on()
    {
        ManagedOidc.Validate(new ManagedOidcOptions { Enabled = false, DisableLocalLogin = false, Providers = [Provider()] }).Should().BeEmpty();
        ManagedOidc.Validate(new ManagedOidcOptions { Enabled = false }).Should().BeEmpty();
        ManagedOidc.Validate(new ManagedOidcOptions { Enabled = true, DisableLocalLogin = false, Providers = [Provider()] }).Should().BeEmpty();
    }

    [Fact]
    public void Local_login_may_be_disabled_when_oidc_is_on_with_a_provider()
    {
        ManagedOidc.Validate(new ManagedOidcOptions { Enabled = true, DisableLocalLogin = true, Providers = [Provider()] }).Should().BeEmpty();
    }

    [Fact]
    public void Disabling_local_login_with_oidc_off_is_refused_once()
    {
        ManagedOidc.Validate(new ManagedOidcOptions { Enabled = false, DisableLocalLogin = true, Providers = [Provider()] })
            .Should().ContainSingle().Which.Should().StartWith("DisableLocalLogin");
    }

    [Fact]
    public void A_provider_without_a_name_is_refused_at_its_own_position()
    {
        var problems = ManagedOidc.Validate(new ManagedOidcOptions { Enabled = true, Providers = [Provider(), Provider(provider => provider.Name = null)] });

        problems.Should().ContainSingle().Which.Should().StartWith("Providers:1:Name");
    }

    [Fact]
    public void The_scope_the_callback_path_and_the_roles_claim_default_when_blank_and_are_trimmed_when_given()
    {
        var blank = ManagedOidc.Build(new ManagedOidcOptions { Enabled = true, Providers = [Provider(provider =>
        {
            provider.Scope = "  ";
            provider.CallbackPath = null;
            provider.RolesClaimName = " ";
        })] }).Providers.Single();
        var given = ManagedOidc.Build(new ManagedOidcOptions { Enabled = true, Providers = [Provider(provider =>
        {
            provider.Scope = " openid groups ";
            provider.CallbackPath = " /signin ";
            provider.RolesClaimName = " roles ";
        })] }).Providers.Single();

        blank.Scope.Should().Be("openid profile email");
        blank.CallbackPath.Should().Be("/oidc/callback");
        blank.RolesClaimName.Should().BeNull();
        given.Scope.Should().Be("openid groups");
        given.CallbackPath.Should().Be("/signin");
        given.RolesClaimName.Should().Be("roles");
    }

    [Fact]
    public void A_build_carries_the_flags_and_the_trimmed_provider_fields()
    {
        var id = Guid.NewGuid();
        var config = ManagedOidc.Build(new ManagedOidcOptions
        {
            Enabled = true,
            DisableLocalLogin = true,
            Providers = [Provider(provider =>
            {
                provider.Id = $" {id} ";
                provider.Name = " idp ";
                provider.ClientSecret = " secret ";
                provider.AutoProvisionUsers = true;
                provider.UseIdpRoles = true;
                provider.TrustEmailForLinking = true;
                provider.SkipTwoFactor = true;
            })],
        });

        config.Enabled.Should().BeTrue();
        config.DisableLocalLogin.Should().BeTrue();
        var built = config.Providers.Single();
        built.Id.Should().Be(id);
        built.Name.Should().Be("idp");
        built.ClientSecret.Should().Be("secret");
        built.AutoProvisionUsers.Should().BeTrue();
        built.UseIdpRoles.Should().BeTrue();
        built.TrustEmailForLinking.Should().BeTrue();
        built.SkipTwoFactor.Should().BeTrue();
    }

    [Fact]
    public void An_oidc_section_adds_the_local_login_monitor_and_no_section_does_not()
    {
        var withSection = Services(new Dictionary<string, string?> { ["Managed:Oidc:Enabled"] = "true" });
        var without = Services(new Dictionary<string, string?> { ["Managed:Other:Enabled"] = "true" });

        withSection.Should().Contain(descriptor => descriptor.ImplementationType == typeof(ManagedOidcLocalLoginMonitor));
        without.Should().NotContain(descriptor => descriptor.ImplementationType == typeof(ManagedOidcLocalLoginMonitor));
        withSection.Should().Contain(descriptor => descriptor.ServiceType == typeof(ManagedOidcLocalLogin));
        without.Should().Contain(descriptor => descriptor.ServiceType == typeof(ManagedOidcLocalLogin));
    }

    private static IServiceCollection Services(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return ManagedOidc.AddOidcFeatureConfig(new ServiceCollection(), configuration);
    }
}
