using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstanceBoundAuditSinkTests
{
    private const string PluginTypeId = "acme-widgets";

    private static (PluginAuditSink Sink, IAuditWriter Writer) Build(Guid instanceId)
    {
        var writer = Substitute.For<IAuditWriter>();
        var services = new ServiceCollection();
        services.AddSingleton(writer);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return (new PluginAuditSink(scopeFactory, PluginTypeId, instanceId), writer);
    }

    [Fact]
    public void Construction_with_empty_instance_id_throws()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IAuditWriter>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var act = () => new PluginAuditSink(scopeFactory, PluginTypeId, Guid.Empty);
        act.Should().Throw<ArgumentException>().WithParameterName("instanceId");
    }

    [Fact]
    public async Task A_plugin_supplied_actorUserId_is_dropped_not_forwarded()
    {
        var instanceId = Guid.NewGuid();
        var (sink, writer) = Build(instanceId);
        AuditEntry? captured = null;
        await writer.WriteAsync(Arg.Do<AuditEntry>(e => captured = e), Arg.Any<CancellationToken>());

        var forgedActor = Guid.NewGuid();
        await sink.WriteAsync("plugin.did.thing", "Widget", actorUserId: forgedActor);

        captured.Should().NotBeNull();
        captured!.ActorUserId.Should().BeNull("a plugin can never set the audit actor");
    }

    [Fact]
    public async Task The_instance_id_is_stamped_as_the_source_entity_when_none_supplied()
    {
        var instanceId = Guid.NewGuid();
        var (sink, writer) = Build(instanceId);
        AuditEntry? captured = null;
        await writer.WriteAsync(Arg.Do<AuditEntry>(e => captured = e), Arg.Any<CancellationToken>());

        await sink.WriteAsync("plugin.did.thing", "Widget");

        captured!.EntityId.Should().Be(instanceId, "the sink stamps its bound instance id as the source");
    }

    [Fact]
    public async Task A_caller_supplied_entityId_is_preserved()
    {
        var instanceId = Guid.NewGuid();
        var (sink, writer) = Build(instanceId);
        AuditEntry? captured = null;
        await writer.WriteAsync(Arg.Do<AuditEntry>(e => captured = e), Arg.Any<CancellationToken>());

        var target = Guid.NewGuid();
        await sink.WriteAsync("plugin.did.thing", "Widget", entityId: target);

        captured!.EntityId.Should().Be(target, "an explicit target entity is the audit subject, not overwritten");
    }

    [Fact]
    public async Task A_row_with_a_caller_supplied_entity_still_names_the_plugin_type_and_instance()
    {
        var instanceId = Guid.NewGuid();
        var (sink, writer) = Build(instanceId);
        AuditEntry? captured = null;
        await writer.WriteAsync(Arg.Do<AuditEntry>(e => captured = e), Arg.Any<CancellationToken>());

        await sink.WriteAsync("plugin.permissions.granted", "plugin", entityId: Guid.NewGuid(), metadata: new { by = "admin" });

        captured!.Action.Should().Be("plugin/acme-widgets/plugin.permissions.granted");
        captured.Metadata.Should().BeOfType<PluginAuthoredAuditMetadata>()
            .Which.Should().Match<PluginAuthoredAuditMetadata>(m => m.PluginTypeId == PluginTypeId && m.PluginInstanceId == instanceId);
    }

    [Fact]
    public async Task The_stored_metadata_names_the_plugin_type_instance_action_and_data_in_camel_case()
    {
        var instanceId = Guid.NewGuid();
        var (sink, writer) = Build(instanceId);
        AuditEntry? captured = null;
        await writer.WriteAsync(Arg.Do<AuditEntry>(e => captured = e), Arg.Any<CancellationToken>());

        await sink.WriteAsync("widget.paired", "Device", metadata: new Dictionary<string, object?> { ["by"] = "admin" });

        var json = AuditWriter.Entity(captured!, DateTimeOffset.UnixEpoch).MetadataJson;
        using var doc = JsonDocument.Parse(json!);
        doc.RootElement.GetProperty("pluginTypeId").GetString().Should().Be(PluginTypeId);
        doc.RootElement.GetProperty("pluginInstanceId").GetGuid().Should().Be(instanceId);
        doc.RootElement.GetProperty("action").GetString().Should().Be("widget.paired");
        doc.RootElement.GetProperty("data").GetProperty("by").GetString().Should().Be("admin");
    }

    [Fact]
    public async Task An_action_or_entity_type_past_the_column_length_is_cut_to_fit_and_the_full_action_kept_in_metadata()
    {
        var (sink, writer) = Build(Guid.NewGuid());
        AuditEntry? captured = null;
        await writer.WriteAsync(Arg.Do<AuditEntry>(e => captured = e), Arg.Any<CancellationToken>());
        var action = "widget." + new string('a', 200);

        await sink.WriteAsync(action, new string('e', 150));

        captured!.Action.Should().HaveLength(PluginAuditSink.MaxColumnLength).And.StartWith("plugin/acme-widgets/widget.");
        captured.EntityType.Should().HaveLength(PluginAuditSink.MaxColumnLength);
        captured.Metadata.Should().BeOfType<PluginAuthoredAuditMetadata>().Which.Action.Should().Be(action);
    }
}
