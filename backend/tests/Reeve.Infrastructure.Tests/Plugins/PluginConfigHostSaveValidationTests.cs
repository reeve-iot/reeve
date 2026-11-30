using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using Policy = Reeve.Infrastructure.Tests.Plugins.PluginManagementServiceSecretParameterPolicyTests;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginConfigHostSaveValidationTests
{
    private static readonly PluginConfigField[] Schema =
    [
        new("OnvifHost", "ONVIF address", PluginConfigFieldType.Text, false, false, null, null),
        new("BrokerUrl", "Broker URL", PluginConfigFieldType.Text, false, false, null, null),
        new("Label", "Label", PluginConfigFieldType.Text, false, false, null, null),
    ];

    private static readonly string[] Hosts = ["config:OnvifHost:host", "config:BrokerUrl:url"];

    [Theory]
    [InlineData("OnvifHost", "http://192.168.1.20", false)]
    [InlineData("BrokerUrl", "broker.local:1883", false)]
    [InlineData("OnvifHost", "192.168.1.20:8899", true)]
    [InlineData("BrokerUrl", "mqtts://broker.local", true)]
    [InlineData("OnvifHost", "", true)]
    [InlineData("Label", "not a host at all", true)]
    public async Task Creating_an_instance_refuses_a_value_that_does_not_parse_in_its_mode_naming_the_field(
        string field, string value, bool accepted)
    {
        await using var db = Policy.CreateDb();
        var (service, _, _) = Policy.CreateService(db, Schema, requestedHosts: Hosts);

        var create = () => service.CreateInstanceAsync(Guid.NewGuid(),
            new CreatePluginInstanceRequest(Policy.TypeId, "Camera", false, new Dictionary<string, string> { [field] = value }),
            CancellationToken.None);

        if (accepted)
        {
            await create.Should().NotThrowAsync();
            (await db.PluginInstances.CountAsync()).Should().Be(1);
        }
        else
        {
            (await create.Should().ThrowAsync<PluginConfigFieldInvalidException>())
                .Which.InvalidFields.Should().Equal(field);
            (await db.PluginInstances.CountAsync()).Should().Be(0);
        }
    }

    [Theory]
    [InlineData("not a host", false)]
    [InlineData("camera.local", true)]
    public async Task Editing_an_instance_refuses_a_value_that_does_not_parse_in_its_mode(string value, bool accepted)
    {
        await using var db = Policy.CreateDb();
        var (service, _, _) = Policy.CreateService(db, Schema, requestedHosts: Hosts);
        var id = await Policy.SeedInstanceAsync(db, enabled: false);

        var update = () => service.UpdateInstanceAsync(Guid.NewGuid(), id,
            new UpdatePluginInstanceRequest("Camera", null, new Dictionary<string, string> { ["OnvifHost"] = value }),
            CancellationToken.None);

        if (accepted)
            await update.Should().NotThrowAsync<PluginConfigFieldInvalidException>();
        else
            (await update.Should().ThrowAsync<PluginConfigFieldInvalidException>()).Which.InvalidFields.Should().Equal("OnvifHost");
    }

    [Theory]
    [InlineData("not a host", false)]
    [InlineData("camera.local", true)]
    public async Task Editing_an_instance_whose_plugin_is_not_loaded_checks_the_fields_the_installed_manifest_reads(string value, bool accepted)
    {
        await using var db = Policy.CreateDb();
        var (service, _, _) = Policy.CreateService(db, Schema, requestedHosts: [], factoryLoaded: false);
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), Guid.NewGuid(), "1.0.0", DateTimeOffset.UnixEpoch, $$"""
            {
              "pluginTypeId": "{{Policy.TypeId}}", "version": "1.0.0", "displayName": "Camera", "dllAssetName": "Camera.dll",
              "sha256": "{{new string('a', 64)}}", "minBackendVersion": "1.0.0",
              "permissions": ["http.outbound"], "hosts": ["config:OnvifHost:host"]
            }
            """, "registry.example/camera:1.0.0", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
        var id = await Policy.SeedInstanceAsync(db, enabled: false);

        var update = () => service.UpdateInstanceAsync(Guid.NewGuid(), id,
            new UpdatePluginInstanceRequest("Camera", null, new Dictionary<string, string> { ["OnvifHost"] = value }),
            CancellationToken.None);

        if (accepted)
            await update.Should().NotThrowAsync<PluginConfigFieldInvalidException>();
        else
            (await update.Should().ThrowAsync<PluginConfigFieldInvalidException>()).Which.InvalidFields.Should().Equal("OnvifHost");
    }

    [Theory]
    [InlineData("***")]
    [InlineData("ref:home-vault:app/adapter#BROKER")]
    public async Task An_edit_that_keeps_a_secret_or_binds_a_reference_is_not_checked_at_save(string kept)
    {
        await using var db = Policy.CreateDb();
        var schema = new[] { new PluginConfigField("BrokerUrl", "Broker URL", PluginConfigFieldType.Password, false, true, null, null) };
        var (service, _, _) = Policy.CreateService(db, schema, requestedHosts: ["config:BrokerUrl:url"]);
        var id = await Policy.SeedInstanceAsync(db, enabled: false);

        var keep = () => service.UpdateInstanceAsync(Guid.NewGuid(), id,
            new UpdatePluginInstanceRequest("Camera", null, new Dictionary<string, string> { ["BrokerUrl"] = kept }),
            CancellationToken.None);
        var typed = () => service.UpdateInstanceAsync(Guid.NewGuid(), id,
            new UpdatePluginInstanceRequest("Camera", null, new Dictionary<string, string> { ["BrokerUrl"] = "broker.local" }),
            CancellationToken.None);

        await keep.Should().NotThrowAsync<PluginConfigFieldInvalidException>();
        (await typed.Should().ThrowAsync<PluginConfigFieldInvalidException>()).Which.InvalidFields.Should().Equal("BrokerUrl");
    }

    [Fact]
    public async Task A_plugin_without_config_host_tokens_keeps_its_fields_free_form()
    {
        await using var db = Policy.CreateDb();
        var (service, _, _) = Policy.CreateService(db, Schema, requestedHosts: ["api.example.com"]);

        var create = () => service.CreateInstanceAsync(Guid.NewGuid(),
            new CreatePluginInstanceRequest(Policy.TypeId, "Camera", false, new Dictionary<string, string> { ["OnvifHost"] = "not a host" }),
            CancellationToken.None);

        await create.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_instance_read_lists_the_hosts_its_config_fields_resolve_to()
    {
        await using var db = Policy.CreateDb();
        var (service, _, _) = Policy.CreateService(db, Schema, requestedHosts: Hosts);
        var created = await service.CreateInstanceAsync(Guid.NewGuid(),
            new CreatePluginInstanceRequest(Policy.TypeId, "Camera", false, new Dictionary<string, string>
            {
                ["OnvifHost"] = "[fd00::20]:8080",
                ["BrokerUrl"] = "mqtts://user:secret@broker.local",
            }),
            CancellationToken.None);

        var read = await service.GetInstanceAsync(Guid.NewGuid(), created.Id, CancellationToken.None);

        read.ConfigHosts.Should().BeEquivalentTo(new[]
        {
            new PluginInstanceConfigHostDto("OnvifHost", "fd00::20", 8080),
            new PluginInstanceConfigHostDto("BrokerUrl", "broker.local", 8883),
        });
    }

    [Fact]
    public async Task The_instance_read_lists_no_host_for_a_token_the_grant_withholds()
    {
        await using var db = Policy.CreateDb();
        var (service, _, _) = Policy.CreateService(db, Schema, requestedHosts: Hosts);
        db.PluginGrants.Add(new PluginGrant(PluginGrant.BundledRepositoryId, Policy.TypeId,
            [PluginPermissions.HttpOutbound], [], ["config:BrokerUrl:url"], DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var created = await service.CreateInstanceAsync(Guid.NewGuid(),
            new CreatePluginInstanceRequest(Policy.TypeId, "Camera", false, new Dictionary<string, string>
            {
                ["OnvifHost"] = "192.168.1.20",
                ["BrokerUrl"] = "mqtts://broker.local",
            }),
            CancellationToken.None);

        var read = await service.GetInstanceAsync(Guid.NewGuid(), created.Id, CancellationToken.None);

        read.ConfigHosts.Should().Equal(new PluginInstanceConfigHostDto("BrokerUrl", "broker.local", 8883));
    }
}
