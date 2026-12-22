using System.Threading.Channels;
using Reeve.Application.Generations;
using Reeve.Domain.Alerts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;

namespace Reeve.Api.Hubs;

public sealed class SocketAccessRecheckService(
    AdminConnectionRegistry adminConnections,
    CredentialConnectionRegistry connections,
    IConfigView<AccessState> access) : BackgroundService
{
    private readonly Channel<bool> requests =
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Request() => requests.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        access.Changed += Request;
        try
        {
            while (await requests.Reader.WaitToReadAsync(stoppingToken))
            {
                requests.Reader.TryRead(out _);
                await RecheckAsync();
            }
        }
        finally
        {
            access.Changed -= Request;
        }
    }

    internal async Task RecheckAsync()
    {
        if (access.TryGet() is not { } state) return;

        foreach (var userId in connections.UserIds())
        {
            if (state.StatusOf(userId) is not (null or UserStatus.Active)) connections.AbortUser(userId);
        }

        await adminConnections.RecheckAsync(userId => HeldCodes(state, userId));
    }

    private static HashSet<string>? HeldCodes(AccessState state, Guid userId) => state.StatusOf(userId) switch
    {
        null => null,
        UserStatus.Active => AlertAccess.RealtimePermissionCodes
            .Where(code => AuthorizationPolicyEvaluator.HasPermission(state.RoleCodesOf(userId), code))
            .ToHashSet(StringComparer.Ordinal),
        _ => [],
    };
}
