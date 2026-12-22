using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginTypeViewTests : IDisposable
{
    private const string TypeId = "acme.driver";
    private const string OtherId = "acme.other";
    private const string FixtureBlock = "pool-fixture.echo";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly PooledPartsRig rig = new();
    private readonly FakePluginInstallationRecords rows = new();
    private readonly IPooledTypeRelease release = Substitute.For<IPooledTypeRelease>();
    private readonly PluginsOptions options = new();
    private readonly PooledPluginFactories factories;
    private readonly PluginTypeView view;
    private string? developmentDirectory;

    public PluginTypeViewTests()
    {
        factories = PooledFactories.FactoriesOver(new PooledBindings(), rig.Time);
        var retirements = TestBlockRetirements.Create(
            rig.Blocks, rig.Records, new TestBlockRetirements.ScriptedLiveRuns([]), rig.Time, rig.Gate);
        view = new PluginTypeView(
            rows, EmptyInstallRecords.Scopes(),
            new PluginDevelopmentDirectory(Options.Create(options), NullLogger<PluginDevelopmentDirectory>.Instance),
            new NativePluginCatalogue(HostRuntimeVersion.Current, Options.Create(options)),
            factories, rig.Plugins, rig.Registrar(), InertTypeVerification.Instance, release, retirements,
            rig.AlertSubscribers, rig.Records, rig.Gate, NullLogger<PluginTypeView>.Instance);
    }

    public void Dispose()
    {
        if (developmentDirectory is not null)
            Directory.Delete(developmentDirectory, recursive: true);
    }

    private static BlockTypeDescriptor Block(string blockTypeId) =>
        PooledPartsRig.FixtureBlock(FixtureBlock) with { BlockTypeId = blockTypeId };

    private PluginInstallation Install(JsonObject manifest)
    {
        var row = rows.Add(manifest["pluginTypeId"]!.GetValue<string>(), manifest["version"]!.GetValue<string>());
        row.SetArtifactSnapshot(StoredPlugins.Digest, manifest.ToJsonString());
        return row;
    }

    private Task RefreshAsync() => view.RefreshAsync(CancellationToken.None);

    [Fact]
    public async Task A_row_registers_its_factory_its_matchers_and_its_blocks()
    {
        Install(StoredPlugins.Manifest(TypeId, matcherType: "mdns", blocks: Block("acme.send")));

        await RefreshAsync();

        var registered = rig.Plugins.FindRegistered(TypeId)!;
        registered.Version.Should().Be("1.0.0");
        registered.Factory.DisplayName.Should().Be(StoredPlugins.DisplayName);
        rig.Plugins.MatcherIndex.HasMatchersFor(TypeId).Should().BeTrue();
        rig.Blocks.OwnedBy(TypeId).Should().ContainSingle().Which.BlockTypeId.Should().Be("acme.send");
    }

    [Fact]
    public async Task A_row_without_a_factory_is_a_type_without_instances()
    {
        Install(StoredPlugins.Manifest(TypeId, withFactory: false, blocks: Block("acme.send")));

        await RefreshAsync();

        rig.Plugins.IsLoaded(TypeId).Should().BeFalse();
        rig.Plugins.IsInstanceless(TypeId, "1.0.0").Should().BeTrue();
        rig.Blocks.Find("acme.send").Should().NotBeNull();
    }

    [Fact]
    public async Task A_new_version_replaces_the_factory_the_matchers_and_the_blocks()
    {
        var row = Install(StoredPlugins.Manifest(TypeId, matcherType: "mdns", blocks: Block("acme.old")));
        await RefreshAsync();
        row.SetInstalledVersion("2.0.0", DateTimeOffset.UnixEpoch);
        row.SetArtifactSnapshot(new string('c', 64), StoredPlugins.Manifest(TypeId, "2.0.0", blocks: Block("acme.new")).ToJsonString());

        await RefreshAsync();

        var registered = rig.Plugins.FindRegistered(TypeId)!;
        registered.Version.Should().Be("2.0.0");
        registered.Factory.Should().BeOfType<PooledPluginFactory>()
            .Which.Build.Should().BeOfType<PluginBuildRef.Artifact>().Which.ArtifactSha256.Should().Be(new string('c', 64));
        rig.Plugins.MatcherIndex.HasMatchersFor(TypeId).Should().BeFalse();
        rig.Blocks.OwnedBy(TypeId).Select(block => block.BlockTypeId).Should().Equal("acme.new");
    }

    [Fact]
    public async Task An_unchanged_row_keeps_its_factory()
    {
        Install(StoredPlugins.Manifest(TypeId));
        await RefreshAsync();
        var factory = rig.Plugins.Find(TypeId);

        await RefreshAsync();

        rig.Plugins.Find(TypeId).Should().BeSameAs(factory);
    }

    [Fact]
    public async Task A_removed_row_withdraws_the_type_and_everything_it_owns()
    {
        Install(StoredPlugins.Manifest(TypeId, matcherType: "mdns", blocks: Block("acme.send")));
        await RefreshAsync();
        rig.AlertSubscribers.Holding.Add(TypeId);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Records.Changed += _ =>
        {
            if (rig.Records.Read(TypeId).Retirement is { Result: BlockRetirementResult.Removed })
                retired.TrySetResult();
        };
        rows.Clear();

        await RefreshAsync();
        await retired.Task.WaitAsync(Bound);

        rig.Plugins.IsLoaded(TypeId).Should().BeFalse();
        rig.Plugins.MatcherIndex.HasMatchersFor(TypeId).Should().BeFalse();
        rig.Blocks.OwnedBy(TypeId).Should().BeEmpty();
        rig.AlertSubscribers.Holding.Should().BeEmpty();
        release.Received(1).Release(TypeId);
    }

    [Fact]
    public async Task A_broken_row_carries_its_reason_and_does_not_stop_the_others()
    {
        rows.Add(TypeId);
        Install(StoredPlugins.Manifest(OtherId));

        await RefreshAsync();

        rig.Plugins.IsLoaded(OtherId).Should().BeTrue();
        rig.Plugins.IsLoaded(TypeId).Should().BeFalse();
        rig.Plugins.RefusalOf(TypeId)!.Code.Should().Be(NativePluginRefusals.NotStored);
        rig.Records.Occurrences.ForType(TypeId).Should().ContainSingle()
            .Which.LatestReason.Should().Contain("Install the plugin again");
    }

    [Fact]
    public async Task A_type_that_fails_while_it_is_applied_does_not_stop_the_others_and_is_tried_again()
    {
        rig.AlertSubscribers.Answer = new Reeve.Infrastructure.Plugins.Repairs.AlertSubscriberReplacement("busy");
        rig.AlertSubscribers.Holding.Add(TypeId);
        Install(StoredPlugins.Manifest(TypeId));
        Install(StoredPlugins.Manifest(OtherId));
        await RefreshAsync();
        rig.Plugins.IsLoaded(OtherId).Should().BeTrue();
        var attempts = rig.AlertSubscribers.Replacements.Count;

        rig.AlertSubscribers.Answer = new Reeve.Infrastructure.Plugins.Repairs.AlertSubscriberReplacement();
        await RefreshAsync();
        await RefreshAsync();

        rig.AlertSubscribers.Replacements.Should().HaveCount(attempts + 1, "the failed type is applied once more and then left alone");
    }

    [Fact]
    public async Task A_development_build_wins_over_the_row_of_its_type_until_it_is_removed()
    {
        developmentDirectory = Path.Combine(Path.GetTempPath(), "development-" + Guid.NewGuid().ToString("N"));
        var build = Directory.CreateDirectory(Path.Combine(developmentDirectory, "driver"));
        File.WriteAllText(Path.Combine(build.FullName, StoredPlugins.EntryAssembly), string.Empty);
        File.WriteAllText(
            Path.Combine(build.FullName, InstalledPluginManifest.FileName), StoredPlugins.Manifest(TypeId, "0.9.0").ToJsonString());
        options.PluginsDirectory = developmentDirectory;
        Install(StoredPlugins.Manifest(TypeId, "3.0.0"));

        await RefreshAsync();

        var developed = rig.Plugins.FindRegistered(TypeId)!;
        developed.Version.Should().Be("0.9.0");
        developed.Factory.Should().BeOfType<PooledPluginFactory>()
            .Which.Build.Should().Be(new PluginBuildRef.InDirectory(Path.Combine(build.FullName, StoredPlugins.EntryAssembly)));

        build.Delete(recursive: true);
        await RefreshAsync();

        rig.Plugins.FindRegistered(TypeId)!.Version.Should().Be("3.0.0");
    }
}
