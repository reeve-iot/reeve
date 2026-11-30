using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;

using Reeve.Workloads.Domain;
namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class ConsentColumnJsonProfileTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);

    private static WorkloadPrivilegeRequirements SampleProfile() => new()
    {
        Kind = WorkloadKind.SingleNode,
        HostNetwork = true,
        Mdns = true,
        Ipv6Required = false,
        Privileged = false,
        RunAsRoot = true,
        HostDbus = true,
        TunDevice = false,
        Capabilities = new HashSet<string> { "NET_ADMIN", "NET_RAW" },
        DevicePaths = new HashSet<string> { "/dev/ttyACM0" },
        DbusPaths = new HashSet<string> { "/var/run/dbus" },
        NodeLocalState = new NodeLocalStateRequirement { Criticality = VolumeCriticality.Critical },
        UnsupportedPodPatchDigest = null,
        Volumes = new[]
        {
            new VolumeRequirement { Id = "cache", Size = "512Mi", Criticality = VolumeCriticality.Recoverable },
        },
    };

    private static ConsentedDeploymentProfile SampleDeployment() =>
        new(new Dictionary<string, WorkloadPrivilegeRequirements> { ["zwave"] = SampleProfile() });

    private static PluginGrant NewGrant() => new(
        Guid.NewGuid(), "acme.zwave",
        grantedCodes: new[] { "workloads.deploy" },
        grantedDeviceTypes: Array.Empty<string>(),
        grantedHosts: Array.Empty<string>(),
        createdAtUtc: T0);

    [Fact]
    public void A_new_grant_has_no_consented_profile()
    {
        NewGrant().ConsentedProfile.Should().BeNull();
    }

    [Fact]
    public void SetConsentedProfile_stores_the_profile_and_bumps_updated_at()
    {
        var grant = NewGrant();
        var t1 = T0.AddMinutes(3);

        grant.SetConsentedProfile(SampleDeployment(), t1);

        grant.ConsentedProfile.Should().NotBeNull();
        grant.ConsentedProfile!.Workloads.Should().ContainKey("zwave");
        grant.UpdatedAtUtc.Should().Be(t1);
        grant.CreatedAtUtc.Should().Be(T0);
    }

    [Fact]
    public void SetConsentedProfile_null_clears_it()
    {
        var grant = NewGrant();
        grant.SetConsentedProfile(SampleDeployment(), T0.AddMinutes(1));
        grant.ConsentedProfile.Should().NotBeNull();

        grant.SetConsentedProfile(null, T0.AddMinutes(2));
        grant.ConsentedProfile.Should().BeNull();
    }

    [Fact]
    public void Profile_survives_a_json_serialize_deserialize_cycle_equal()
    {
        var original = SampleDeployment();

        var json = ConsentColumnJson.SerializeProfile(original);
        var restored = ConsentColumnJson.DeserializeProfile(json);

        restored.Should().NotBeNull();
        restored.Should().BeEquivalentTo(original, "the profile is stored verbatim and must round-trip losslessly");
    }

    [Fact]
    public void Enums_serialize_as_strings_not_ordinals()
    {
        var json = ConsentColumnJson.SerializeProfile(SampleDeployment());

        json.Should().Contain("single-node");
        json.Should().Contain("recoverable");
        json.Should().Contain("critical");
        json.Should().NotMatchRegex("\"kind\"\\s*:\\s*\\d");
    }

    [Fact]
    public void RoundTrip_through_the_entity_accessor_is_equal()
    {
        var grant = NewGrant();
        var deployment = SampleDeployment();
        grant.SetConsentedProfile(deployment, T0.AddMinutes(1));

        var json = ConsentColumnJson.SerializeProfile(grant.ConsentedProfile!);
        var reloaded = NewGrant();
        reloaded.SetConsentedProfile(ConsentColumnJson.DeserializeProfile(json), T0.AddMinutes(2));

        reloaded.ConsentedProfile.Should().BeEquivalentTo(deployment);
    }

    [Fact]
    public void Deserializing_null_or_blank_yields_null()
    {
        ConsentColumnJson.DeserializeProfile(null).Should().BeNull();
        ConsentColumnJson.DeserializeProfile("").Should().BeNull();
        ConsentColumnJson.DeserializeProfile("   ").Should().BeNull();
    }

    [Fact]
    public void A_multi_workload_deployment_round_trips_all_workloads()
    {
        var deployment = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["matter"] = SampleProfile() with { Kind = WorkloadKind.SingleNode, HostDbus = false, DbusPaths = new HashSet<string>() },
            ["zwave"] = SampleProfile(),
        });

        var restored = ConsentColumnJson.DeserializeProfile(ConsentColumnJson.SerializeProfile(deployment));
        restored!.Workloads.Keys.Should().BeEquivalentTo(new[] { "matter", "zwave" });
        restored.Workloads["matter"].HostDbus.Should().BeFalse();
        restored.Workloads["zwave"].HostDbus.Should().BeTrue();
    }

    [Fact]
    public void Round_tripped_profile_still_covers_itself_subset_semantics_survive_persistence()
    {
        var deployment = SampleDeployment();
        var restored = ConsentColumnJson.DeserializeProfile(ConsentColumnJson.SerializeProfile(deployment))!;

        var original = deployment.Workloads["zwave"];
        var roundTripped = restored.Workloads["zwave"];
        original.Covers(roundTripped, out var reasons).Should().BeTrue();
        reasons.Should().BeEmpty();
    }

    [Fact]
    public void The_consented_attachment_names_round_trip_in_their_order()
    {
        var deployment = SampleDeployment() with
        {
            AttachmentNames = new Dictionary<string, IReadOnlyList<string>> { ["zwave"] = ["lan-b", "lan-a"] },
        };

        var restored = ConsentColumnJson.DeserializeProfile(ConsentColumnJson.SerializeProfile(deployment))!;

        restored.AttachmentNames["zwave"].Should().Equal("lan-b", "lan-a");
    }

    [Fact]
    public void A_profile_stored_without_attachment_names_reads_as_naming_none()
    {
        ConsentColumnJson.DeserializeProfile(PreEpicProfileJson(hostNetwork: false))!.AttachmentNames.Should().BeEmpty();
    }

    private static string PreEpicProfileJson(bool hostNetwork) => $$"""
        {
          "workloads": {
            "zwave": {
              "kind": "single-node",
              "hostNetwork": {{(hostNetwork ? "true" : "false")}},
              "mdns": true,
              "ipv6Required": false,
              "privileged": false,
              "runAsRoot": false,
              "hostDbus": false,
              "tunDevice": false,
              "callsBackendRest": false,
              "capabilities": [ "NET_ADMIN" ],
              "devicePaths": [ "/dev/ttyACM0" ],
              "dbusPaths": [],
              "hostPaths": [],
              "nodeLocalState": null,
              "unsupportedPodPatchDigest": null,
              "volumes": []
            }
          }
        }
        """;

    [Theory]
    [InlineData(true, WorkloadNetworkMode.HostNetwork)]
    [InlineData(false, WorkloadNetworkMode.Cluster)]
    public void A_pre_epic_profile_with_no_networkMode_key_back_fills_from_the_hostNetwork_boolean(
        bool hostNetwork, WorkloadNetworkMode expected)
    {
        var json = PreEpicProfileJson(hostNetwork);
        json.Should().NotContain("networkMode", "the fixture must model a grant written BEFORE the field existed");

        var restored = ConsentColumnJson.DeserializeProfile(json);

        restored!.Workloads["zwave"].NetworkMode.Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pre_epic_profile_still_COVERS_its_unchanged_desired_spec(bool hostNetwork)
    {
        var consented = ConsentColumnJson.DeserializeProfile(PreEpicProfileJson(hostNetwork))!.Workloads["zwave"];

        var unchangedDesired = WorkloadPrivilegeRequirements.FromDesiredSpec(PreEpicDesiredSpec(hostNetwork));

        consented.Covers(unchangedDesired, out var reasons).Should().BeTrue();
        reasons.Should().BeEmpty();
    }

    private static WorkloadDesiredSpec PreEpicDesiredSpec(bool hostNetwork) => new()
    {
        GroupInstanceId = Guid.NewGuid(),
        GroupId = "acme.zwave",
        WorkloadId = "zwave",
        InstanceId = Guid.NewGuid(),
        Inst8 = "abcdef01",
        Provider = WorkloadProviderId.Parse("kubernetes"),
        ResourceName = "res",
        SecretName = "sec",
        Labels = new Dictionary<string, string>(),
        Image = "reg/img@sha256:" + new string('a', 64),
        Kind = WorkloadKind.SingleNode,
        Network = new ResolvedNetwork { HostNetwork = hostNetwork, Mdns = true },
        Privileges = new ResolvedPrivileges
        {
            Capabilities = new[] { "NET_ADMIN" },
            DevicePaths = new[] { "/dev/ttyACM0" },
        },
        Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
        SpecHash = "hash",
    };

    [Fact]
    public void The_back_filled_mode_round_trips_and_is_written_as_its_WIRE_spelling()
    {
        var restored = ConsentColumnJson.DeserializeProfile(PreEpicProfileJson(hostNetwork: true))!;

        var rewritten = ConsentColumnJson.SerializeProfile(restored);

        rewritten.Should().Contain("\"networkMode\":\"hostNetwork\"");
        ConsentColumnJson.DeserializeProfile(rewritten)!.Workloads["zwave"].NetworkMode
            .Should().Be(WorkloadNetworkMode.HostNetwork);
    }

    [Fact]
    public void An_explicit_operatorNetwork_mode_survives_the_round_trip_unchanged()
    {
        var deployment = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            ["zwave"] = SampleProfile() with { HostNetwork = false, NetworkMode = WorkloadNetworkMode.OperatorNetwork },
        });

        var restored = ConsentColumnJson.DeserializeProfile(ConsentColumnJson.SerializeProfile(deployment))!;

        restored.Workloads["zwave"].NetworkMode.Should().Be(WorkloadNetworkMode.OperatorNetwork);
    }

    [Fact]
    public void Sets_serialize_in_a_stable_ordinal_order_regardless_of_insertion_order()
    {
        var a = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["w"] = SampleProfile() with
            {
                Capabilities = new HashSet<string> { "NET_ADMIN", "NET_RAW", "SYS_ADMIN" },
                DevicePaths = new HashSet<string> { "/dev/ttyUSB0", "/dev/ttyACM0", "/dev/ttyUSB1" },
                DbusPaths = new HashSet<string> { "/run/dbus", "/var/run/dbus" },
            },
        });
        var b = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["w"] = SampleProfile() with
            {
                Capabilities = new HashSet<string> { "SYS_ADMIN", "NET_ADMIN", "NET_RAW" },
                DevicePaths = new HashSet<string> { "/dev/ttyUSB1", "/dev/ttyUSB0", "/dev/ttyACM0" },
                DbusPaths = new HashSet<string> { "/var/run/dbus", "/run/dbus" },
            },
        });

        var jsonA = ConsentColumnJson.SerializeProfile(a);
        var jsonB = ConsentColumnJson.SerializeProfile(b);

        jsonB.Should().Be(jsonA, "canonical JSON must be independent of set insertion order");
        jsonA.Should().Contain("[\"NET_ADMIN\",\"NET_RAW\",\"SYS_ADMIN\"]");
        jsonA.Should().Contain("[\"/dev/ttyACM0\",\"/dev/ttyUSB0\",\"/dev/ttyUSB1\"]");
    }

    [Fact]
    public void Canonical_serialization_still_round_trips_to_an_equal_profile()
    {
        var original = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["w"] = SampleProfile() with
            {
                Capabilities = new HashSet<string> { "SYS_ADMIN", "NET_ADMIN" },
                DevicePaths = new HashSet<string> { "/dev/ttyUSB1", "/dev/ttyUSB0" },
            },
        });
        var restored = ConsentColumnJson.DeserializeProfile(ConsentColumnJson.SerializeProfile(original));
        restored.Should().BeEquivalentTo(original, "sorting the array on write must not change the set's membership on read");
    }

    [Fact]
    public void Workloads_dictionary_serializes_in_stable_ordinal_key_order_regardless_of_insertion_order()
    {
        var a = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["zwave"] = SampleProfile(),
            ["bluetooth"] = SampleProfile() with { HostDbus = false, DbusPaths = new HashSet<string>() },
            ["matter"] = SampleProfile() with { HostNetwork = false },
        });
        var b = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["matter"] = SampleProfile() with { HostNetwork = false },
            ["zwave"] = SampleProfile(),
            ["bluetooth"] = SampleProfile() with { HostDbus = false, DbusPaths = new HashSet<string>() },
        });

        var jsonA = ConsentColumnJson.SerializeProfile(a);
        var jsonB = ConsentColumnJson.SerializeProfile(b);

        jsonB.Should().Be(jsonA, "canonical JSON must be independent of Workloads dictionary insertion order");
        jsonA.IndexOf("\"bluetooth\"", StringComparison.Ordinal)
            .Should().BeLessThan(jsonA.IndexOf("\"matter\"", StringComparison.Ordinal));
        jsonA.IndexOf("\"matter\"", StringComparison.Ordinal)
            .Should().BeLessThan(jsonA.IndexOf("\"zwave\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Reordered_workloads_dictionary_still_round_trips_to_an_equal_profile()
    {
        var original = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
        {
            ["zwave"] = SampleProfile(),
            ["matter"] = SampleProfile() with { HostDbus = false, DbusPaths = new HashSet<string>() },
        });
        var restored = ConsentColumnJson.DeserializeProfile(ConsentColumnJson.SerializeProfile(original));
        restored.Should().BeEquivalentTo(original, "sorting the dictionary keys on write must not change membership or values on read");
    }
}
