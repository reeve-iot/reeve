using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Application.Authorization;
using Reeve.Domain.Permissions;
using NSubstitute;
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
              "sha256": "{{new string('a', 64)}}", "minSdkVersion": "1.0.0",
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

    [Fact]
    public async Task A_viewer_reads_an_instance_without_its_configuration_values_and_a_manager_keeps_them()
    {
        await using var db = Policy.CreateDb();
        var (manager, _, _) = Policy.CreateService(db, Schema, requestedHosts: Hosts);
        var created = await manager.CreateInstanceAsync(Guid.NewGuid(),
            new CreatePluginInstanceRequest(Policy.TypeId, "Camera", false, new Dictionary<string, string>
            {
                ["OnvifHost"] = "192.168.1.20",
                ["BrokerUrl"] = "mqtts://broker.local",
            }),
            CancellationToken.None);
        var (viewer, _, _) = Policy.CreateService(
            db, Schema, requestedHosts: Hosts, held: PermissionCodes.IntegrationsView);

        var read = await viewer.GetInstanceAsync(Guid.NewGuid(), created.Id, CancellationToken.None);
        var listed = (await viewer.GetInstancesAsync(Guid.NewGuid(), CancellationToken.None)).Single();
        var managed = await manager.GetInstanceAsync(Guid.NewGuid(), created.Id, CancellationToken.None);

        foreach (var shown in new[] { read, listed })
        {
            shown.DisplayName.Should().Be("Camera");
            shown.HealthStatus.Should().Be(managed.HealthStatus);
            shown.Config.Should().BeNull();
            shown.ConfigHosts.Should().BeNull();
        }

        managed.Config.Should().ContainKey("BrokerUrl").WhoseValue.Should().Be("mqtts://broker.local");
    }

    [Theory]
    [InlineData(PluginHealthStatus.Faulted, "The value ref:vault:app/adapter#API_KEY is not available.")]
    [InlineData(PluginHealthStatus.Unhealthy, "Workload 'broker' is Failed: ref:vault:app/adapter#API_KEY is missing.")]
    [InlineData(PluginHealthStatus.Healthy, "Connected to broker.local:1883.")]
    public async Task A_viewer_gets_no_text_about_an_instance_although_this_replica_waits_for_nothing(
        PluginHealthStatus status, string message)
    {
        await using var db = Policy.CreateDb();
        var instanceId = await Policy.SeedInstanceAsync(db, enabled: true);
        var instances = Substitute.For<IPluginInstanceManager>();
        var (manager, _, _) = Policy.CreateService(db, instances: instances);
        var (viewer, _, _) = Policy.CreateService(db, instances: instances, held: PermissionCodes.IntegrationsView);
        instances.GetHealth(instanceId).Returns(new PluginHealthReport(status, message, DateTimeOffset.UnixEpoch));
        instances.GetHostUpgradeRequired(instanceId).Returns("It needs a newer host.");
        instances.GetArtifactRejected(instanceId).Returns("broker.local refused the artifact");

        var read = await viewer.GetInstanceAsync(Guid.NewGuid(), instanceId, CancellationToken.None);
        var listed = (await viewer.GetInstancesAsync(Guid.NewGuid(), CancellationToken.None)).Single();
        var managed = await manager.GetInstanceAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

        foreach (var shown in new[] { read, listed })
        {
            shown.HealthStatus.Should().Be(status.ToString());
            shown.WaitingForSecret.Should().BeFalse();
            shown.HealthMessage.Should().BeNull();
            shown.ReplicaHealthMessage.Should().BeNull();
            shown.HostUpgradeReason.Should().Be(WithheldText.Marker);
            shown.ArtifactRejectedReason.Should().Be(WithheldText.Marker);
            shown.Views.Should().BeNull();
            shown.InstanceActions.Should().BeNull();
        }

        managed.HealthMessage.Should().Be(message);
        managed.HostUpgradeReason.Should().Be("It needs a newer host.");
    }

    [Fact]
    public async Task A_viewer_cannot_create_change_or_delete_an_instance()
    {
        await using var db = Policy.CreateDb();
        var (viewer, _, _) = Policy.CreateService(db, held: PermissionCodes.IntegrationsView);
        Func<Task>[] writes =
        [
            () => viewer.CreateInstanceAsync(Guid.NewGuid(),
                new CreatePluginInstanceRequest(Policy.TypeId, "Camera", false, new Dictionary<string, string>()), CancellationToken.None),
            () => viewer.UpdateInstanceAsync(Guid.NewGuid(), Guid.NewGuid(),
                new UpdatePluginInstanceRequest("Camera", null, new Dictionary<string, string>()), CancellationToken.None),
            () => viewer.DeleteInstanceAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None),
            () => viewer.ReloadInstanceAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None),
        ];

        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<UnauthorizedAccessException>();
        }

        db.PluginInstances.Should().BeEmpty();
    }
}
