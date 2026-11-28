using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Auditing;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginAuditSink : IPluginAuditSink
{
    internal const int MaxColumnLength = 100;

    private readonly IServiceScopeFactory scopeFactory;
    private readonly string pluginTypeId;
    private readonly Guid instanceId;

    public PluginAuditSink(IServiceScopeFactory scopeFactory, string pluginTypeId, Guid instanceId)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        if (instanceId == Guid.Empty)
            throw new ArgumentException("Instance id is required.", nameof(instanceId));
        this.scopeFactory = scopeFactory;
        this.pluginTypeId = pluginTypeId;
        this.instanceId = instanceId;
    }

    public static string ActionPrefix(string pluginTypeId) => $"plugin/{pluginTypeId}/";

    public async Task WriteAsync(
        string action,
        string entityType,
        Guid? entityId = null,
        Guid? actorUserId = null,
        object? metadata = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await writer.WriteAsync(
            new AuditEntry(
                ActorUserId: null,
                Bounded(ActionPrefix(pluginTypeId) + action),
                Bounded(entityType),
                entityId ?? instanceId,
                new PluginAuthoredAuditMetadata(pluginTypeId, instanceId, action, metadata)),
            cancellationToken);
    }

    private static string Bounded(string value)
    {
        if (value.Length <= MaxColumnLength)
        {
            return value;
        }

        var cut = char.IsHighSurrogate(value[MaxColumnLength - 1]) ? MaxColumnLength - 1 : MaxColumnLength;
        return value[..cut];
    }
}

internal sealed record PluginAuthoredAuditMetadata(
    [property: JsonPropertyName("pluginTypeId")] string PluginTypeId,
    [property: JsonPropertyName("pluginInstanceId")] Guid PluginInstanceId,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("data")] object? Data);
