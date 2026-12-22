using System.Collections.Frozen;
using System.Collections.Immutable;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolDesiredSetsTests
{
    private const string PoolA = "pool-a";
    private const string Type = "fixture.plugin";

    private readonly Guid first = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly Guid second = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private readonly FakeBuilds builds = new();

    [Fact]
    public async Task The_set_of_a_pool_holds_its_enabled_instances_of_the_types_assigned_to_it_stamped_with_the_head_it_was_read_from()
    {
        var inputs = Inputs(
            head: 41,
            rows: new() { [first] = Row(Type, true, 3), [second] = Row(Type, false, 1), [Guid.NewGuid()] = Row("other.plugin", true, 1) },
            assignments: new() { [Type] = PoolA, ["other.plugin"] = "pool-b" });

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        var set = desired.Should().BeOfType<PoolDesired.Ready>().Which.Set;
        set.Generation.Should().Be(41);
        set.Instances.Should().ContainSingle().Which.Should().Be(new DesiredInstance(first, new InstanceBuild(Type, "sha-1", "digest-1", 3, "Plugin.dll", PoolDesiredSets.GrantFingerprintOf(PluginGrantTypeState.None))));
    }

    [Fact]
    public async Task A_pool_that_holds_no_instance_gets_an_empty_set_so_that_its_supervisor_stops_what_moved_away()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1) }, new() { [Type] = "pool-b" });

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        desired.Should().BeOfType<PoolDesired.Ready>().Which.Set.Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_the_committed_generation_names_at_another_version_than_this_replica_loaded_keeps_the_replica_silent()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1) }, new() { [Type] = PoolA }, installed: new() { [Type] = "2.0.0" });
        builds.Loaded[Type] = new PooledTypeLoad.Loaded("1.0.0");

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        desired.Should().BeOfType<PoolDesired.Silent>().Which.Reason.Should().Contain("1.0.0").And.Contain("2.0.0");
        builds.Built.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_loaded_the_version_the_generation_names_sends_the_build_it_holds()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1) }, new() { [Type] = PoolA }, installed: new() { [Type] = "2.0.0" });
        builds.Loaded[Type] = new PooledTypeLoad.Loaded("2.0.0");

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        desired.Should().BeOfType<PoolDesired.Ready>().Which.Set.Instances.Should().ContainSingle();
    }

    [Fact]
    public async Task A_type_this_replica_has_not_loaded_at_all_keeps_the_replica_silent()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1) }, new() { [Type] = PoolA });
        builds.Loaded.Clear();

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        desired.Should().BeOfType<PoolDesired.Silent>();
    }

    [Fact]
    public async Task A_type_refused_on_this_replica_leaves_its_instances_out_names_the_cause_and_does_not_silence_the_other_types_of_the_pool()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1), [second] = Row("kept.plugin", true, 1) }, new() { [Type] = PoolA, ["kept.plugin"] = PoolA });
        builds.Loaded[Type] = new PooledTypeLoad.Refused("The manifest of the plugin is missing.");
        builds.Loaded["kept.plugin"] = new PooledTypeLoad.Loaded("1.0.0");

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        var ready = desired.Should().BeOfType<PoolDesired.Ready>().Subject;
        ready.Set.Instances.Select(instance => instance.InstanceId).Should().Equal(second);
        ready.Refused.Should().ContainSingle().Which.Should().Be(new RefusedInstance(first, Type, "The manifest of the plugin is missing."));
    }

    [Fact]
    public async Task A_type_that_is_behind_on_this_replica_still_silences_the_pool_beside_a_type_that_is_refused()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1), [second] = Row("kept.plugin", true, 1) }, new() { [Type] = PoolA, ["kept.plugin"] = PoolA });
        builds.Loaded[Type] = new PooledTypeLoad.Refused("refused");
        builds.Loaded.Remove("kept.plugin");

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        desired.Should().BeOfType<PoolDesired.Silent>();
    }

    [Fact]
    public async Task A_build_that_cannot_be_opened_makes_only_the_instances_of_its_type_unready_and_names_the_cause()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1), [second] = Row("kept.plugin", true, 1) }, new() { [Type] = PoolA, ["kept.plugin"] = PoolA });
        builds.Unopenable.Add(Type);

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        var ready = desired.Should().BeOfType<PoolDesired.Ready>().Subject;
        ready.Set.Instances.Select(instance => instance.InstanceId).Should().Equal(second);
        ready.Set.Unready.Should().Equal(first);
        ready.Refused.Should().ContainSingle().Which.Text.Should().Contain(Type).And.Contain("storage is unreachable");
    }

    [Fact]
    public async Task A_type_loaded_from_another_artifact_of_the_same_version_keeps_the_replica_silent()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1) }, new() { [Type] = PoolA }, installed: new() { [Type] = "2.0.0" }, artifact: new string('a', 64));
        builds.Loaded[Type] = new PooledTypeLoad.Loaded("2.0.0", new string('b', 64));

        var desired = await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None);

        desired.Should().BeOfType<PoolDesired.Silent>();
        builds.Built.Should().BeEmpty();
    }

    [Fact]
    public async Task A_change_of_the_configuration_revision_or_of_the_grants_of_the_type_changes_the_build_and_nothing_else_does()
    {
        var baseline = await BuildOfAsync(Inputs(41, new() { [first] = Row(Type, true, 3) }, new() { [Type] = PoolA }));
        var sameLater = await BuildOfAsync(Inputs(99, new() { [first] = Row(Type, true, 3) }, new() { [Type] = PoolA }));
        var revised = await BuildOfAsync(Inputs(42, new() { [first] = Row(Type, true, 4) }, new() { [Type] = PoolA }));
        var granted = await BuildOfAsync(Inputs(42, new() { [first] = Row(Type, true, 3) }, new() { [Type] = PoolA }, grants: new() { [Type] = Grant("network") }));
        var regranted = await BuildOfAsync(Inputs(42, new() { [first] = Row(Type, true, 3) }, new() { [Type] = PoolA }, grants: new() { [Type] = Grant("network", "devices") }));

        sameLater.Should().Be(baseline);
        revised.Should().NotBe(baseline);
        granted.Should().NotBe(baseline);
        regranted.Should().NotBe(granted);
    }

    [Fact]
    public async Task A_new_build_of_the_files_changes_the_build_of_every_instance_of_the_type()
    {
        var inputs = Inputs(41, new() { [first] = Row(Type, true, 1), [second] = Row(Type, true, 1) }, new() { [Type] = PoolA });
        var before = (await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None)).Should().BeOfType<PoolDesired.Ready>().Subject.Set.Instances;
        builds.Sha = "sha-2";

        var after = (await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None)).Should().BeOfType<PoolDesired.Ready>().Subject.Set.Instances;

        after.Select(instance => instance.Build.AssemblySha256).Should().OnlyContain(sha => sha == "sha-2");
        before.Select(instance => instance.Build.AssemblySha256).Should().OnlyContain(sha => sha == "sha-1");
        builds.Built.Count(typeId => typeId == Type).Should().Be(2);
    }

    private async Task<InstanceBuild> BuildOfAsync(PluginConfig inputs) =>
        (await PoolDesiredSets.BuildAsync(PoolA, inputs, builds, CancellationToken.None)).Should().BeOfType<PoolDesired.Ready>().Subject.Set.Instances.Single().Build;

    private static PluginInstanceRowState Row(string type, bool enabled, long revision) => new(type, enabled, revision);

    private static PluginGrantTypeState Grant(params string[] codes) => new(
        new Dictionary<Guid, PluginGrantRow> { [Guid.Parse("00000000-0000-0000-0000-0000000000aa")] = new(Guid.Parse("00000000-0000-0000-0000-0000000000aa"), [.. codes], ImmutableArray<string>.Empty, ImmutableArray<string>.Empty) }.ToFrozenDictionary());

    private PluginConfig Inputs(
        long head,
        Dictionary<Guid, PluginInstanceRowState> rows,
        Dictionary<string, string> assignments,
        Dictionary<string, string>? installed = null,
        Dictionary<string, PluginGrantTypeState>? grants = null,
        string? artifact = null)
    {
        foreach (var typeId in rows.Values.Select(row => row.PluginTypeId).Distinct())
        {
            builds.Loaded.TryAdd(typeId, new PooledTypeLoad.Loaded("1.0.0"));
        }

        var types = new Dictionary<string, PluginTypeEntry>();
        foreach (var (typeId, version) in installed ?? [])
        {
            types[typeId] = new PluginTypeEntry(typeId, Guid.Empty, version, artifact, SignatureStatus.Verified);
        }

        return new PluginConfig(
            head,
            new PluginInstanceState(rows.ToFrozenDictionary()),
            new PluginPoolAssignmentState(assignments.ToFrozenDictionary(pair => pair.Key.ToLowerInvariant(), pair => pair.Value)),
            new PluginTypeState(types.ToFrozenDictionary(pair => pair.Key.ToLowerInvariant(), pair => pair.Value)),
            new PluginGrantState((grants ?? []).ToFrozenDictionary(pair => pair.Key.ToLowerInvariant(), pair => pair.Value)),
            PluginPoolState.Build([], null));
    }

    private sealed class FakeBuilds : IPooledTypeBuilds
    {
        public Dictionary<string, PooledTypeLoad> Loaded { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Built { get; } = [];

        public HashSet<string> Unopenable { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Sha { get; set; } = "sha-1";

        PooledTypeLoad IPooledTypeBuilds.LoadOf(string pluginTypeId, string? installedVersion) => Loaded.GetValueOrDefault(pluginTypeId) ?? new PooledTypeLoad.Behind();

        public Task<PooledTypeBuild> BuildAsync(string pluginTypeId, CancellationToken cancellationToken)
        {
            Built.Add(pluginTypeId);
            if (Unopenable.Contains(pluginTypeId))
            {
                throw new IOException("The storage is unreachable.");
            }

            return Task.FromResult(new PooledTypeBuild(Sha, "digest-1", "Plugin.dll"));
        }
    }
}
