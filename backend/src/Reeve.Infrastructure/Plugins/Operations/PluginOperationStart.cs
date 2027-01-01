using Reeve.Contracts;

namespace Reeve.Infrastructure.Plugins.Operations;

public sealed record PluginOperationStart(
    PluginOperationKind Kind,
    string PluginTypeId,
    Guid? RepositoryId,
    string? FromVersion,
    string? ToVersion,
    Guid ActorUserId,
    bool IsSubscriptionAttempt = false);
