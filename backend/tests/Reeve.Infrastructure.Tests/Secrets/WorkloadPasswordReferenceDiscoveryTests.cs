using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Secrets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class WorkloadPasswordReferenceDiscoveryTests
{
    [Fact]
    public void Discovery_names_only_password_typed_parameters_in_the_installed_manifest()
    {
        const string manifest = """{"deployment":{"workloads":[{"id":"bridge","parameters":[{"name":"networkKey","type":"password"},{"name":"serialPort","type":"devicePath"},{"name":"endpoint","type":"string"}]}]}}""";

        var discoveredNames = ScopedSecretRefreshHost.ReadWorkloadPasswordNames(manifest);

        discoveredNames.Should().BeEquivalentTo("networkKey");
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{\"deployment\":{\"workloads\":[{\"parameters\":{}}]}}")]
    [InlineData("{\"deployment\":{\"workloads\":[{\"parameters\":[{\"type\":4,\"name\":\"x\"}]}]}}")]
    public void Malformed_manifest_is_reported_as_unknown_without_throwing(string manifest)
    {
        ScopedSecretRefreshHost.ReadWorkloadPasswordNames(manifest).Should().BeNull();
    }

    [Fact]
    public void Missing_manifest_allows_reference_fallback_for_the_instance()
    {
        ScopedSecretRefreshHost.ShouldRefreshWorkloadParameter("unlisted", manifestKnown: false, null).Should().BeTrue();
        ScopedSecretRefreshHost.ShouldRefreshWorkloadParameter("unlisted", manifestKnown: true,
            new HashSet<string>(StringComparer.Ordinal) { "password" }).Should().BeFalse();
        ScopedSecretRefreshHost.ShouldRefreshWorkloadParameter("password", manifestKnown: true,
            new HashSet<string>(StringComparer.Ordinal) { "password" }).Should().BeTrue();
    }

    [Fact]
    public void Malformed_manifest_uses_the_unknown_manifest_fallback_for_all_reference_names()
    {
        var passwordNames = ScopedSecretRefreshHost.ReadWorkloadPasswordNames("not-json");

        passwordNames.Should().BeNull();
        ScopedSecretRefreshHost.ShouldRefreshWorkloadParameter("unlisted", manifestKnown: false, passwordNames).Should().BeTrue();
    }

    [Fact]
    public void Startup_reference_collection_includes_deployment_settings_without_exposing_the_value()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek_REF"] = "ref:home:apps/reeve#token",
            ["BUILD_REF"] = "unrelated",
            ["OrdinarySetting"] = "ignored",
            ["Empty_REF"] = " "
        }).Build();

        var references = ScopedSecretRefreshHost.CollectSettingReferences(configuration);

        references.Should().ContainSingle().Which.Should().Be(new SecretReferenceOccurrence(
            "home:apps/reeve#token", "setting", "deployment", "DataProtection:Kek"));
    }

    [Fact]
    public void Refresh_reference_set_excludes_deployment_settings()
    {
        var references = ScopedSecretRefreshHost.CollectRefreshReferences(
        [
            new SecretReferenceOccurrence("home:apps/plugin#token", "plugin-instance", "instance-1", "token"),
            new SecretReferenceOccurrence("home:apps/startup#password", "setting", "deployment", "Database:Password")
        ]);

        references.Should().BeEquivalentTo("home:apps/plugin#token");
    }
}
