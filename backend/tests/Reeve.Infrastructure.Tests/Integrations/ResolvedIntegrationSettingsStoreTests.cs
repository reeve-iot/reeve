using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Integrations;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class ResolvedIntegrationSettingsStoreTests
{
    [Fact]
    public async Task Plugin_read_refuses_and_audits_a_reference_outside_the_secret_field_set()
    {
        const string reference = "ref:vault:home/plugin#token@3";
        var audit = Substitute.For<IAuditWriter>();
        var act = () => ResolvedIntegrationSettingsStore.ResolvePluginConfigAsync(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["host"] = reference },
            [new PluginConfigField("host", "Host", PluginConfigFieldType.Text, false, false, null, null)],
            [],
            Substitute.For<ISecretResolver>(),
            audit,
            CancellationToken.None);

        await act.Should().ThrowAsync<SecretProviderException>()
            .Where(error => error.Kind == SecretProviderFailureKind.InvalidReference);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Plugin_read_resolves_a_reference_retained_by_a_masked_write()
    {
        const string reference = "ref:vault:home/plugin#token@3";
        var merged = SecretReferenceMerge.Merge(reference, "***", reference);
        merged.PreserveStoredForm.Should().BeTrue();
        merged.StoredValue.Should().Be(reference);

        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync("vault:home/plugin#token@3", Arg.Any<CancellationToken>())
            .Returns(new SecretValue("resolved-value"));
        var config = await ResolvedIntegrationSettingsStore.ResolvePluginConfigAsync(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["apiToken"] = merged.StoredValue! },
            [new PluginConfigField("apiToken", "API token", PluginConfigFieldType.Text, false, true, null, null)],
            [],
            resolver,
            Substitute.For<IAuditWriter>(),
            CancellationToken.None);

        config["apiToken"].Should().Be("resolved-value");
        await resolver.Received(1).ResolveAsync("vault:home/plugin#token@3", Arg.Any<CancellationToken>());
    }

    private sealed class PluginFacing : IDisposable
    {
        public readonly ReeveDbContext Db = new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        public readonly IntegrationSettingsStore Inner;
        public readonly ResolvedIntegrationSettingsStore Store;

        public PluginFacing()
        {
            Inner = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(Db, new EphemeralDataProtectionProvider(),
                NullLogger<IntegrationSettingsStore>.Instance);
            Store = new ResolvedIntegrationSettingsStore(Inner, Substitute.For<ISecretResolver>(), Substitute.For<IAuditWriter>(),
                new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()));
        }

        public async Task<Guid> AddInstanceAsync(string typeId, Dictionary<string, string> config)
        {
            var id = Guid.NewGuid();
            Db.PluginInstances.Add(new Reeve.Domain.Entities.PluginInstance(id, typeId, typeId, true, DateTimeOffset.UnixEpoch));
            await Db.SaveChangesAsync();
            await Inner.SaveRawInstanceConfigAsync(id, config, ["token"], DateTimeOffset.UnixEpoch);
            return id;
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Plugin_cannot_delete_a_config_that_holds_a_reference()
    {
        using var facing = new PluginFacing();
        const string reference = "ref:vault:home/plugin#token";
        var id = await facing.AddInstanceAsync("acme", new() { ["token"] = reference, ["host"] = "h" });

        var delete = () => facing.Store.DeleteInstanceConfigAsync(id);

        await delete.Should().ThrowAsync<InvalidOperationException>();
        (await facing.Inner.GetRawInstanceConfigAsync(id))["token"].Should().Be(reference);
    }

    [Fact]
    public async Task Plugin_can_delete_a_config_without_references()
    {
        using var facing = new PluginFacing();
        var id = await facing.AddInstanceAsync("acme", new() { ["token"] = "literal", ["host"] = "h" });

        await facing.Store.DeleteInstanceConfigAsync(id);

        (await facing.Inner.GetRawInstanceConfigAsync(id)).Should().BeEmpty();
    }

    public enum InstanceKey { Own, Sibling, OtherType }

    private static async Task<(Guid Target, string StoredJson)> SeedRawAccessTargetAsync(PluginFacing facing, InstanceKey which)
    {
        var own = await facing.AddInstanceAsync("acme", new() { ["token"] = "ref:vault:home/own#token" });
        var sibling = await facing.AddInstanceAsync("acme", new() { ["token"] = "ref:vault:home/sibling#token" });
        var other = await facing.AddInstanceAsync("other", new() { ["token"] = "ref:vault:home/other#token" });
        var target = which switch { InstanceKey.Own => own, InstanceKey.Sibling => sibling, _ => other };
        var key = target.ToString("N");
        var stored = (await facing.Db.IntegrationSettings.AsNoTracking()
            .SingleAsync(row => row.IntegrationKey == key && row.SettingKey == "settings")).ValueJson;
        return (target, stored);
    }

    [Theory]
    [InlineData(InstanceKey.Own)]
    [InlineData(InstanceKey.Sibling)]
    [InlineData(InstanceKey.OtherType)]
    public async Task Plugin_cannot_write_an_instance_settings_row_through_the_raw_value_api(InstanceKey which)
    {
        using var facing = new PluginFacing();
        var (target, stored) = await SeedRawAccessTargetAsync(facing, which);

        var write = () => facing.Store.SaveValueAsync(target.ToString("N"), "settings",
            new Dictionary<string, string> { ["token"] = "ref:vault:home/stolen#token" }, DateTimeOffset.UnixEpoch, CancellationToken.None);

        await write.Should().ThrowAsync<InvalidOperationException>();
        var key = target.ToString("N");
        (await facing.Db.IntegrationSettings.AsNoTracking()
            .SingleAsync(row => row.IntegrationKey == key && row.SettingKey == "settings")).ValueJson.Should().Be(stored);
    }

    [Theory]
    [InlineData(InstanceKey.Own)]
    [InlineData(InstanceKey.Sibling)]
    [InlineData(InstanceKey.OtherType)]
    public async Task Plugin_cannot_read_an_instance_settings_row_through_the_raw_value_api(InstanceKey which)
    {
        using var facing = new PluginFacing();
        var (target, _) = await SeedRawAccessTargetAsync(facing, which);

        var read = () => facing.Store.GetValueAsync<Dictionary<string, string>>(target.ToString("N"), "settings", CancellationToken.None);

        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Plugin_keeps_raw_value_access_to_its_own_non_instance_keys()
    {
        using var facing = new PluginFacing();

        await facing.Store.SaveValueAsync("acme", "tokens", new Dictionary<string, string> { ["a"] = "b" }, DateTimeOffset.UnixEpoch, CancellationToken.None);

        (await facing.Store.GetValueAsync<Dictionary<string, string>>("acme", "tokens", CancellationToken.None))!["a"].Should().Be("b");
    }
}
