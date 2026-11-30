using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Tests.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class ManagedOidcTests : IDisposable
{
    private const string First = "11111111-1111-1111-1111-111111111111";
    private const string Second = "22222222-2222-2222-2222-222222222222";
    private const string Secret = "client-secret-value-0123456789";

    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Provider(string id, string extra = ", \"ClientSecret\": \"" + Secret + "\"") =>
        "{ \"Id\": \"" + id + "\", \"Name\": \"idp-" + id[..2] + "\", \"Issuer\": \"https://idp.example/" + id[..2] + "\", "
        + "\"AuthorizationEndpoint\": \"https://idp.example/authorize\", \"TokenEndpoint\": \"https://idp.example/token\", \"ClientId\": \"reeve\"" + extra + " }";

    private static string Document(string flags, params string[] providers) =>
        "{ \"Managed\": { \"Oidc\": { " + flags + " \"Providers\": [" + string.Join(",", providers) + "] } } }";

    private async Task BootAsync(string document)
    {
        harness.Write("oidc.json", document);
        harness.BootOidc();
        await harness.ValidateAsync();
    }

    private async Task<IReadOnlyList<string>> RefusalAsync(string document)
    {
        harness.Write("oidc.json", document);
        harness.BootOidc();
        var boot = () => harness.ValidateAsync();
        return (await boot.Should().ThrowAsync<ManagedConfigurationException>()).Which.Reasons;
    }

    [Fact]
    public async Task The_declared_providers_with_their_ids_and_secrets_are_the_record()
    {
        await BootAsync(Document("\"Enabled\": true,", Provider(First), Provider(Second)));

        var config = harness.Oidc.TryGet()!;
        harness.Oidc.IsManaged.Should().BeTrue();
        config.Enabled.Should().BeTrue();
        config.Providers.Select(provider => provider.Id).Should().Equal(Guid.Parse(First), Guid.Parse(Second));
        config.Providers.Should().NotBeEmpty().And.OnlyContain(provider => provider.ClientSecret == Secret);
        config.Providers[0].Scope.Should().NotBeNullOrWhiteSpace();
        config.Providers[0].MetadataAddress.Should().EndWith("/.well-known/openid-configuration");
        harness.Oidc.Invoking(feature => feature.EnsureWritable()).Should().Throw<FeatureManagedException>();
    }

    [Fact]
    public async Task An_unknown_key_is_refused_by_name_and_the_secret_is_not_in_the_reason()
    {
        var reasons = await RefusalAsync(Document("\"Enabled\": true,", Provider(First, ", \"ClientSecret\": \"" + Secret + "\", \"Colour\": \"red\"")));

        reasons.Should().Contain(reason => reason.Contains("Providers:0:Colour"));
        reasons.Should().NotBeEmpty().And.OnlyContain(reason => !reason.Contains(Secret));
    }

    [Fact]
    public async Task A_provider_id_declared_twice_is_refused_by_name()
    {
        var reasons = await RefusalAsync(Document("\"Enabled\": true,", Provider(First), Provider(First.ToUpperInvariant())));

        reasons.Should().Contain(reason => reason.Contains("Providers:1:Id") && reason.Contains("more than once"));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task A_provider_without_a_usable_id_is_refused(string id)
    {
        var reasons = await RefusalAsync(Document("\"Enabled\": true,", Provider(id)));

        reasons.Should().Contain(reason => reason.Contains("Providers:0:Id"));
    }

    [Fact]
    public async Task A_provider_that_declares_no_id_is_refused()
    {
        var reasons = await RefusalAsync(Document("\"Enabled\": true,", Provider(First).Replace("\"Id\": \"" + First + "\", ", string.Empty)));

        reasons.Should().Contain(reason => reason.Contains("Providers:0:Id"));
    }

    [Fact]
    public async Task A_provider_without_a_client_secret_is_refused_without_a_value_in_the_reason()
    {
        var reasons = await RefusalAsync(Document("\"Enabled\": true,", Provider(First, string.Empty)));

        reasons.Should().ContainSingle().Which.Should().Contain("Providers:0:ClientSecret");
    }

    [Fact]
    public async Task Two_sources_for_one_secret_are_refused_without_naming_either_value()
    {
        var reasons = await RefusalAsync(Document("\"Enabled\": true,", Provider(First, ", \"ClientSecret\": \"" + Secret + "\", \"ClientSecret_FILE\": \"/run/secrets/idp\"")));

        reasons.Should().ContainSingle().Which.Should().Contain("more than one source").And.NotContain(Secret).And.NotContain("/run/secrets/idp");
    }

    [Fact]
    public async Task An_issuer_that_is_not_an_http_url_is_refused()
    {
        var reasons = await RefusalAsync(Document("\"Enabled\": true,", Provider(First).Replace("https://idp.example/11", "ftp://idp.example/11")));

        reasons.Should().Contain(reason => reason.Contains("Providers:0:Issuer"));
    }

    [Fact]
    public async Task Enabling_without_a_provider_is_refused()
    {
        (await RefusalAsync(Document("\"Enabled\": true,"))).Should().Contain(reason => reason.Contains("at least one provider"));
    }

    [Fact]
    public async Task Disabling_local_login_while_oidc_is_off_is_refused()
    {
        (await RefusalAsync(Document("\"DisableLocalLogin\": true,", Provider(First)))).Should().Contain(reason => reason.Contains("DisableLocalLogin requires Enabled"));
    }
}
