using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class VaultProviderOperationalDetailsTests
{
    [Theory]
    [InlineData("kubernetes", "operator-role", "kubernetes-prod")]
    [InlineData("approle", null, "approle")]
    public void Operational_projection_reports_auth_role_and_mount(string method, string? role, string expectedMount)
    {
        using var provider = new VaultSecretProvider(new VaultProviderOptions
        {
            Id = "home", Address = "https://vault.example", KvMount = "secret", AllowedPrefixes = ["home/"],
            Auth = new VaultAuthenticationOptions
            {
                Method = method,
                Kubernetes = new VaultKubernetesAuthOptions { Role = "operator-role", MountPath = "kubernetes-prod" },
                AppRole = new VaultAppRoleAuthOptions { RoleId = new VaultCredentialFileOptions { File = "/run/secrets/role-id" } }
            }
        }, new HttpClient());

        provider.OperationalDetails.AuthRole.Should().Be(role);
        provider.OperationalDetails.AuthMountPath.Should().Be(expectedMount);
        JsonSerializer.Serialize(provider.OperationalDetails).Should().NotContain("/run/secrets/role-id");
    }

    [Fact]
    public void Operational_projection_reports_connection_and_ca_source_without_material()
    {
        const string certificateBody = "private-certificate-material";
        using var provider = new VaultSecretProvider(new VaultProviderOptions
        {
            Id = "home",
            Address = "https://vault.example",
            KvMount = "secret",
            CaBundle = $"-----BEGIN CERTIFICATE-----{certificateBody}-----END CERTIFICATE-----",
            AllowedPrefixes = ["home/"],
            Auth = new VaultAuthenticationOptions
            {
                Method = "token",
                Token = new VaultTokenAuthOptions { File = "/run/secrets/vault-token" }
            }
        }, new HttpClient());

        var details = provider.OperationalDetails;
        var serialized = JsonSerializer.Serialize(details);

        details.Address.Should().Be("https://vault.example");
        details.KvMount.Should().Be("secret");
        details.AuthMethod.Should().Be("token");
        details.CaSource.Should().Be("bundle");
        serialized.Should().NotContain(certificateBody);
        serialized.Should().NotContain("/run/secrets/vault-token");
    }
}
