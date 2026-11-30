using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Xunit;
using Reeve.Workloads.Providers.Docker;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class DockerProviderSettingsSchemaTests
{
    private static readonly JsonSerializerOptions ProductionOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Phase1_document_without_phase2_fields_loads_with_defaults_and_preserves_all_phase1_fields()
    {
        const string phase1Json = """
        {
          "provider": "docker",
          "providers": {
            "docker": {
              "socketUri": "unix:///var/run/docker.sock",
              "networkName": "reeve-net",
              "volumeNamePrefix": "reeve_",
              "registryCredentials": [
                {
                  "hostPattern": "registry.example.com:5000",
                  "username": "reeve",
                  "token": "s3cr3t"
                }
              ]
            }
          }
        }
        """;

        var settings = JsonSerializer.Deserialize<WorkloadOrchestratorSettings>(phase1Json, ProductionOptions);

        settings.Should().NotBeNull();

        settings!.Provider.Should().Be(DockerProvider.Id);
        var docker = DockerProviderSettings.From(settings);
        docker.SocketUri.Should().Be("unix:///var/run/docker.sock");
        docker.NetworkName.Should().Be("reeve-net");
        docker.RegistryCredentials.Should().ContainSingle();

        var credential = docker.RegistryCredentials[0];
        credential.HostPattern.Should().Be("registry.example.com:5000");
        credential.Username.Should().Be("reeve");
        credential.Token.Should().Be("s3cr3t");

        credential.AuthType.Should().Be(RegistryAuthType.Basic);
    }

    [Theory]
    [InlineData(RegistryAuthType.Basic, "basic")]
    [InlineData(RegistryAuthType.Bearer, "bearer")]
    public void AuthType_round_trips_as_spec_string(RegistryAuthType authType, string expectedWire)
    {
        var credential = new RegistryCredential
        {
            HostPattern = "registry.example.com:5000",
            Username = "reeve",
            Token = "s3cr3t",
            AuthType = authType,
        };

        var json = JsonSerializer.Serialize(credential, ProductionOptions);

        json.Should().Contain($"\"authType\":\"{expectedWire}\"");

        var back = JsonSerializer.Deserialize<RegistryCredential>(json, ProductionOptions);
        back!.AuthType.Should().Be(authType);
    }

    [Fact]
    public void Full_settings_round_trip_preserves_all_fields()
    {
        var original = new WorkloadOrchestratorSettings { Provider = DockerProvider.Id }.WithProvider(
            DockerProvider.Id,
            new DockerProviderSettings
            {
                SocketUri = "tcp://docker:2375",
                NetworkName = "reeve-net",
                RegistryCredentials =
                [
                    new RegistryCredential
                    {
                        HostPattern = "registry.example.com:5000",
                        Username = "reeve",
                        Token = "s3cr3t",
                        AuthType = RegistryAuthType.Bearer,
                    },
                ],
            });

        var json = JsonSerializer.Serialize(original, ProductionOptions);
        var round = JsonSerializer.Deserialize<WorkloadOrchestratorSettings>(json, ProductionOptions);

        round.Should().NotBeNull();
        round!.Provider.Should().Be(DockerProvider.Id);
        var docker = DockerProviderSettings.From(round);
        docker.SocketUri.Should().Be("tcp://docker:2375");
        docker.NetworkName.Should().Be("reeve-net");
        docker.RegistryCredentials.Should().ContainSingle();
        docker.RegistryCredentials[0].AuthType.Should().Be(RegistryAuthType.Bearer);
        docker.RegistryCredentials[0].HostPattern.Should().Be("registry.example.com:5000");
        docker.RegistryCredentials[0].Username.Should().Be("reeve");
        docker.RegistryCredentials[0].Token.Should().Be("s3cr3t");
    }

    [Fact]
    public void Defaults_are_pinned_on_a_fresh_object()
    {
        var credential = new RegistryCredential { HostPattern = "h", Username = "u", Token = "t" };
        credential.AuthType.Should().Be(RegistryAuthType.Basic);
        ((int)RegistryAuthType.Basic).Should().Be(0, "an absent authType must deserialize to basic");
    }
}
