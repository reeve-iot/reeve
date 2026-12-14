using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class ManagedWasmPlacementsTests
{
    private static readonly string TokenA = PoolTokens.Prefix + new string('A', 43);

    private static PoolsConfig Config(string poolId, params string[] types) =>
        new([new PoolConfig(poolId, poolId, new DeclaredPoolToken(TokenA), types)]);

    private static string WasmManifest(string typeId) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["pluginTypeId"] = typeId,
        ["version"] = "1.0.0",
        ["displayName"] = "Wasm Plugin",
        ["loader"] = "wasm",
        ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
        ["moduleAssetName"] = "plugin.wasm",
        ["abiVersion"] = "1.0.0",
        ["sha256"] = new string('a', 64),
    });

    [Fact]
    public void A_type_installed_as_wasm_that_a_pool_declares_refuses_the_start_naming_the_type_the_pool_and_the_remedy()
    {
        var act = () => ManagedWasmPlacements.Refuse(
            Config("garage", "acme-lock", "acme-sink"), [("acme-sink", WasmManifest("acme-sink")), ("acme-lock", null)]);

        act.Should().Throw<ManagedPoolsRefusedException>()
            .Which.Message.Should().Contain("acme-sink").And.Contain("garage").And.Contain("Remove those types from Managed:Pools")
            .And.NotContain("acme-lock");
    }

    [Fact]
    public void A_wasm_type_that_no_pool_declares_and_a_declared_type_without_a_wasm_manifest_are_accepted()
    {
        var act = () => ManagedWasmPlacements.Refuse(
            Config("garage", "acme-lock", "acme-camera"), [("acme-sink", WasmManifest("acme-sink")), ("acme-lock", null), ("acme-camera", "not json")]);

        act.Should().NotThrow();
    }
}
