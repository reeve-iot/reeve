using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Reeve.Application.Discovery;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;

using Reeve.Workloads.Domain.DesiredSpec;
namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadDeviceGroupIdWriterTests
{
    private const string WorkloadId = "transcoder";
    private const string RenderPath = "/dev/dri/renderD128";
    private static readonly DateTimeOffset Now = new(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    private static WorkloadManifest Manifest(
        WorkloadDeviceGroup group = WorkloadDeviceGroup.Auto,
        int maxCount = 1,
        string parameter = "acc") => new()
        {
            Id = WorkloadId,
            DisplayName = "Transcoder",
            Image = new WorkloadImage { Ref = "ghcr.io/reeve-iot/transcoder", Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.SingleNode,
            Privileges = new WorkloadPrivileges
            {
                Devices = new[] { new WorkloadDevice { Parameter = parameter, MaxCount = maxCount, Group = group } },
            },
            Parameters = new[]
            {
                new WorkloadParameter { Name = parameter, Type = WorkloadParameterType.DevicePath },
                new WorkloadParameter { Name = "logLevel", Type = WorkloadParameterType.Text, Default = "info" },
            },
            Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
        };

    private static async Task<IReadOnlyDictionary<string, string?>> ApplyAsync(
        INodeHardwareInventoryStore store,
        WorkloadManifest manifest,
        IReadOnlyDictionary<string, string?> operatorValues)
    {
        var resolved = WorkloadParameterResolver.Resolve(manifest, operatorValues, KubernetesProvider.Descriptor);
        return await new WorkloadDeviceGroupIdWriter(new NodeHardwareInventoryDeviceGroupSource(store))
            .ApplyAsync(manifest, operatorValues, resolved, CancellationToken.None);
    }

    private static Dictionary<string, string?> Bound(string path) =>
        new(StringComparer.Ordinal) { ["acc"] = path, ["logLevel"] = "debug" };

    [Fact]
    public async Task Exactly_one_matching_row_with_a_numeric_gid_supplies_it()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":993,"vendor":"intel"}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result["acc:gid"].Should().Be("993");
        result["logLevel"].Should().Be("debug");
    }

    [Fact]
    public async Task Exactly_one_matching_row_without_a_gid_attribute_stores_nothing()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"vendor":"intel"}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task Several_nodes_agreeing_on_the_gid_supply_it()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":104}""")
            .With("node-b", RenderPath, """{"gid":104}""")
            .With("node-c", RenderPath, """{"gid":104}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result["acc:gid"].Should().Be("104");
    }

    [Fact]
    public async Task Several_nodes_disagreeing_store_nothing()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":993}""")
            .With("node-b", RenderPath, """{"gid":104}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task A_node_that_recorded_no_gid_makes_the_others_unusable_too()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":993}""")
            .With("node-b", RenderPath, """{"vendor":"amd"}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task No_matching_row_stores_nothing()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", "/dev/dri/renderD129", """{"gid":993}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task A_non_numeric_gid_attribute_is_ignored_rather_than_stored()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":"root"}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task A_gid_written_as_a_decimal_string_is_still_accepted()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":"993"}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result["acc:gid"].Should().Be("993");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_gid_of_zero_or_below_is_ignored(int gid)
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, $$"""{"gid":{{gid}}}""");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task Only_a_group_auto_slot_gets_a_stored_group_id()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":993}""");

        var result = await ApplyAsync(store, Manifest(group: WorkloadDeviceGroup.None), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
        store.PathLookups.Should().Be(0);
    }

    [Fact]
    public async Task A_stale_inventory_row_does_not_supply_a_group_id()
    {
        var store = new FakeNodeHardwareInventoryStore(Now, inventoryTtlMinutes: 60)
            .With("node-a", RenderPath, """{"gid":993}""", age: TimeSpan.FromMinutes(90));

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task Each_index_of_a_multi_device_slot_is_looked_up_independently()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", "/dev/dri/renderD128", """{"gid":993}""")
            .With("node-a", "/dev/dri/renderD130", """{"gid":104}""");
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["acc[0]"] = "/dev/dri/renderD128",
            ["acc[1]"] = "",
            ["acc[2]"] = "/dev/dri/renderD130",
        };

        var result = await ApplyAsync(store, Manifest(maxCount: 3), values);

        result["acc[0]:gid"].Should().Be("993");
        result["acc[2]:gid"].Should().Be("104");
        result.Should().NotContainKey("acc[1]:gid");
    }

    [Fact]
    public async Task A_previously_stored_group_id_is_cleared_when_the_device_moved_to_an_unknown_path()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":993}""");
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["acc"] = "/dev/dri/renderD999",
            ["acc:gid"] = "993",
        };

        var result = await ApplyAsync(store, Manifest(), values);

        result.Should().NotContainKey("acc:gid");
    }

    [Fact]
    public async Task A_previously_stored_group_id_is_replaced_when_the_device_moved_to_a_known_path()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", "/dev/dri/renderD130", """{"gid":104}""");
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["acc"] = "/dev/dri/renderD130",
            ["acc:gid"] = "993",
        };

        var result = await ApplyAsync(store, Manifest(), values);

        result["acc:gid"].Should().Be("104");
    }

    [Fact]
    public async Task An_unbound_auto_slot_stores_nothing_and_never_reads_the_inventory()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, """{"gid":993}""");

        var result = await ApplyAsync(store, Manifest(), new Dictionary<string, string?>(StringComparer.Ordinal));

        result.Should().NotContainKey("acc:gid");
        store.PathLookups.Should().Be(0);
    }

    [Fact]
    public async Task A_malformed_attributes_document_is_ignored_rather_than_thrown()
    {
        var store = new FakeNodeHardwareInventoryStore(Now)
            .With("node-a", RenderPath, "not json at all");

        var result = await ApplyAsync(store, Manifest(), Bound(RenderPath));

        result.Should().NotContainKey("acc:gid");
    }
}
