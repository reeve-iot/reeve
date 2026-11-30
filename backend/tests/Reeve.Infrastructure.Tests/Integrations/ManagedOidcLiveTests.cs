using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Tests.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class ManagedOidcLiveTests : IDisposable
{
    private const string First = "11111111-1111-1111-1111-111111111111";
    private const string Second = "22222222-2222-2222-2222-222222222222";

    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Provider(string id, string secretField, string issuerHost = "idp.example") =>
        "{ \"Id\": \"" + id + "\", \"Name\": \"idp-" + id[..2] + "\", \"Issuer\": \"https://" + issuerHost + "/" + id[..2] + "\", "
        + "\"AuthorizationEndpoint\": \"https://" + issuerHost + "/authorize\", \"TokenEndpoint\": \"https://" + issuerHost + "/token\", \"ClientId\": \"reeve\", " + secretField + " }";

    private static string Plain(string value) => "\"ClientSecret\": \"" + value + "\"";

    private static string FileOf(string path) => "\"ClientSecret_FILE\": \"" + path + "\"";

    private static string Document(params string[] providers) =>
        "{ \"Managed\": { \"Oidc\": { \"Enabled\": true, \"Providers\": [" + string.Join(",", providers) + "] } } }";

    private async Task BootAsync(string document)
    {
        harness.Write("oidc.json", document);
        harness.BootOidc();
        await harness.ValidateAsync();
    }

    private IReadOnlyDictionary<Guid, string?> Secrets() =>
        harness.Oidc.TryGet()!.Providers.ToDictionary(provider => provider.Id, provider => provider.ClientSecret);

    [Fact]
    public async Task A_reorder_keeps_each_boot_resolved_secret_with_its_provider()
    {
        harness.Bindings.Add(FeatureKeys.Oidc, First, "ClientSecret", ManagedSecretForm.File, "/run/secrets/a", "secret-of-first");
        harness.Bindings.Add(FeatureKeys.Oidc, Second, "ClientSecret", ManagedSecretForm.File, "/run/secrets/b", "secret-of-second");
        var first = Provider(First, FileOf("/run/secrets/a"));
        var second = Provider(Second, FileOf("/run/secrets/b"));
        await BootAsync(Document(first, second));

        harness.Write("oidc.json", Document(second, first));
        harness.Poll();

        harness.Error.Should().BeNull();
        harness.Oidc.TryGet()!.Providers.Select(provider => provider.Id).Should().Equal(Guid.Parse(Second), Guid.Parse(First));
        Secrets().Should().Contain(Guid.Parse(First), "secret-of-first").And.Contain(Guid.Parse(Second), "secret-of-second");
    }

    [Fact]
    public async Task A_new_provider_with_a_secret_file_on_a_reload_is_refused_until_a_restart()
    {
        await BootAsync(Document(Provider(First, Plain("plain-secret"))));

        harness.Write("oidc.json", Document(Provider(First, Plain("plain-secret")), Provider(Second, FileOf("/run/secrets/new"))));
        harness.Poll();

        harness.Oidc.TryGet()!.Providers.Should().ContainSingle();
        harness.Error.Should().NotBeNull();
        harness.Error!.Reason.Should().Contain("restart to apply").And.NotContain("/run/secrets/new").And.NotContain("plain-secret");
    }

    [Fact]
    public async Task A_plain_secret_follows_a_reload_and_both_values_are_registered_for_redaction()
    {
        await BootAsync(Document(Provider(First, Plain("first-plain-secret-value"))));
        harness.Secrets.Mask("log first-plain-secret-value").Should().NotContain("first-plain-secret-value");

        harness.Write("oidc.json", Document(Provider(First, Plain("rotated-plain-secret-value"))));
        harness.Poll();

        Secrets()[Guid.Parse(First)].Should().Be("rotated-plain-secret-value");
        harness.Secrets.Mask("log rotated-plain-secret-value").Should().NotContain("rotated-plain-secret-value");
    }

    [Fact]
    public async Task A_boot_resolved_secret_is_registered_for_redaction()
    {
        harness.Bindings.Add(FeatureKeys.Oidc, First, "ClientSecret", ManagedSecretForm.File, "/run/secrets/a", "resolved-file-secret-value");

        await BootAsync(Document(Provider(First, FileOf("/run/secrets/a"))));

        harness.Secrets.Mask("log resolved-file-secret-value").Should().NotContain("resolved-file-secret-value");
    }

    [Fact]
    public async Task A_changed_provider_endpoint_forgets_its_cached_metadata_and_an_unchanged_one_keeps_it()
    {
        await BootAsync(Document(Provider(First, Plain("s1")), Provider(Second, Plain("s2"))));
        var firstAddress = harness.Oidc.TryGet()!.Providers[0].MetadataAddress;
        var secondAddress = harness.Oidc.TryGet()!.Providers[1].MetadataAddress;
        harness.Cache.Set(OidcBackchannelClient.ConfigurationCacheKey(firstAddress), "cached");
        harness.Cache.Set(OidcBackchannelClient.ConfigurationCacheKey(secondAddress), "cached");

        harness.Write("oidc.json", Document(Provider(First, Plain("s1"), "idp.moved.example"), Provider(Second, Plain("s2"))));
        harness.Poll();

        harness.Oidc.TryGet()!.Providers[0].Issuer.Should().Contain("idp.moved.example");
        harness.Cache.TryGetValue(OidcBackchannelClient.ConfigurationCacheKey(firstAddress), out _).Should().BeFalse();
        harness.Cache.TryGetValue(OidcBackchannelClient.ConfigurationCacheKey(secondAddress), out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_host_started_without_the_section_does_not_manage_oidc()
    {
        harness.Write("oidc.json", "{ }");
        harness.BootOidc();
        await harness.ValidateAsync();

        harness.Oidc.IsManaged.Should().BeFalse();
    }

    [Fact]
    public async Task The_boot_record_and_each_reload_are_announced_to_the_local_login_rule()
    {
        await BootAsync(Document(Provider(First, Plain("s1"))));
        var booted = harness.LocalLogin.Announced;
        var release = harness.LocalLogin.Next;

        harness.Write("oidc.json", Document(Provider(First, Plain("s1")), Provider(Second, Plain("s2"))));
        harness.Poll();

        booted!.Providers.Should().ContainSingle();
        release.IsCompleted.Should().BeTrue();
        harness.LocalLogin.Announced!.Providers.Select(provider => provider.Id).Should().Equal(Guid.Parse(First), Guid.Parse(Second));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("\"not-a-provider\"")]
    public async Task A_provider_entry_that_is_not_a_provider_is_refused_at_its_own_position_and_takes_no_secret_of_another(string entry)
    {
        harness.Write("oidc.json", "{ \"Managed\": { \"Oidc\": { \"Enabled\": true, \"Providers\": [" + entry + ", "
            + Provider(First, Plain("secret-of-first")) + "] } } }");
        harness.BootOidc();

        var boot = () => harness.ValidateAsync();

        var reasons = (await boot.Should().ThrowAsync<ManagedConfigurationException>()).Which.Reasons;
        reasons.Should().NotBeEmpty().And.OnlyContain(reason => reason.StartsWith("Providers:0") || reason.StartsWith("Enabled"));
        reasons.Should().Contain(reason => reason.StartsWith("Providers:0:Id"));
        reasons.Should().NotContain(reason => reason.StartsWith("Providers:1"));
    }

    [Fact]
    public async Task A_scalar_provider_entry_does_not_shift_the_secrets_of_the_providers_after_it()
    {
        harness.Write("oidc.json", "{ \"Managed\": { \"Oidc\": { \"Enabled\": true, \"Providers\": [\"junk\", "
            + Provider(First, Plain("secret-of-first")) + ", " + Provider(Second, string.Empty) + "] } } }");
        harness.BootOidc();

        var boot = () => harness.ValidateAsync();

        var reasons = (await boot.Should().ThrowAsync<ManagedConfigurationException>()).Which.Reasons;
        reasons.Should().Contain(reason => reason.StartsWith("Providers:2:ClientSecret"));
        reasons.Should().NotContain(reason => reason.StartsWith("Providers:1"));
        reasons.Should().NotBeEmpty().And.OnlyContain(reason => !reason.Contains("secret-of-first"));
    }
}
