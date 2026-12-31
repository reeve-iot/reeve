using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.Realtime;

public sealed partial class RelayHubLifetimeManager<THub> : DefaultHubLifetimeManager<THub>, IDisposable
    where THub : Hub
{
    private static readonly string HubName = typeof(THub).Name;

    private readonly IClusterBus bus;
    private readonly IBackendReplicas replicas;
    private readonly HubPeers peers;
    private readonly HubAudience<THub> audience;
    private readonly JsonSerializerOptions payloadOptions;
    private readonly ILogger<RelayHubLifetimeManager<THub>> logger;
    private readonly IDisposable subscription;

    public RelayHubLifetimeManager(
        IClusterBus bus,
        IBackendReplicas replicas,
        HubPeers peers,
        HubAudience<THub> audience,
        IOptions<JsonHubProtocolOptions> protocol,
        ILogger<DefaultHubLifetimeManager<THub>> connectionsLogger,
        ILogger<RelayHubLifetimeManager<THub>> logger)
        : base(connectionsLogger)
    {
        this.bus = bus;
        this.replicas = replicas;
        this.peers = peers;
        this.audience = audience;
        this.logger = logger;
        payloadOptions = protocol.Value.PayloadSerializerOptions;
        subscription = bus.Subscribe<HubRelayMessage>(ClusterChannels.HubRelay, DeliverAsync);
    }

    public override Task SendAllAsync(string methodName, object?[] args, CancellationToken cancellationToken = default) =>
        Task.WhenAll(
            base.SendAllAsync(methodName, args, cancellationToken),
            RelayAsync(HubRelayScope.All, [], [], methodName, args));

    public override Task SendGroupAsync(string groupName, string methodName, object?[] args, CancellationToken cancellationToken = default) =>
        Task.WhenAll(
            base.SendGroupAsync(groupName, methodName, args, cancellationToken),
            RelayAsync(HubRelayScope.Groups, [groupName], [], methodName, args));

    public override Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName, object?[] args, CancellationToken cancellationToken = default) =>
        Task.WhenAll(
            base.SendGroupsAsync(groupNames, methodName, args, cancellationToken),
            RelayAsync(HubRelayScope.Groups, groupNames, [], methodName, args));

    public override Task SendGroupExceptAsync(string groupName, string methodName, object?[] args, IReadOnlyList<string> excludedConnectionIds, CancellationToken cancellationToken = default) =>
        Task.WhenAll(
            base.SendGroupExceptAsync(groupName, methodName, args, excludedConnectionIds, cancellationToken),
            RelayAsync(HubRelayScope.Groups, [groupName], excludedConnectionIds, methodName, args));

    public override Task SendUserAsync(string userId, string methodName, object?[] args, CancellationToken cancellationToken = default) =>
        Task.WhenAll(
            base.SendUserAsync(userId, methodName, args, cancellationToken),
            RelayAsync(HubRelayScope.Users, [userId], [], methodName, args));

    public override Task SendUsersAsync(IReadOnlyList<string> userIds, string methodName, object?[] args, CancellationToken cancellationToken = default) =>
        Task.WhenAll(
            base.SendUsersAsync(userIds, methodName, args, cancellationToken),
            RelayAsync(HubRelayScope.Users, userIds, [], methodName, args));

    public void Dispose() => subscription.Dispose();

    private async Task RelayAsync(
        HubRelayScope scope, IReadOnlyList<string> targets, IReadOnlyList<string> excludedConnectionIds, string methodName, object?[] args)
    {
        var listening = peers.Listening(HubName);
        if (listening.Count == 0 || (scope != HubRelayScope.All && targets.Count == 0))
        {
            return;
        }

        try
        {
            var arguments = Array.ConvertAll(
                args, argument => JsonSerializer.SerializeToElement(argument, argument?.GetType() ?? typeof(object), payloadOptions));
            var self = replicas.Self;
            await bus.PublishToAsync(
                listening,
                ClusterChannels.HubRelay,
                new HubRelayMessage(
                    HubName, scope, targets, excludedConnectionIds, methodName, arguments, self.ReplicaId, self.StartedAt),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogRelayFailed(logger, exception, HubName, methodName);
        }
    }

    private Task DeliverAsync(HubRelayMessage message, CancellationToken cancellationToken)
    {
        if (!string.Equals(message.Hub, HubName, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        if (message.Sender() is { } sender)
        {
            audience.RelayedBy(sender);
        }

        object?[] args = [.. message.Arguments];
        return message.Scope switch
        {
            HubRelayScope.All => base.SendAllAsync(message.Method, args, cancellationToken),
            HubRelayScope.Users => base.SendUsersAsync(message.Targets, message.Method, args, cancellationToken),
            _ when message.ExcludedConnectionIds.Count > 0 =>
                base.SendGroupExceptAsync(message.Targets[0], message.Method, args, message.ExcludedConnectionIds, cancellationToken),
            _ => base.SendGroupsAsync(message.Targets, message.Method, args, cancellationToken),
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Hub}.{Method} did not reach the clients of the other replicas.")]
    private static partial void LogRelayFailed(ILogger logger, Exception exception, string hub, string method);
}
