using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Authorization.Reconciling;

public static class AccessConfigGroup
{
    public static IServiceCollection AddAccessConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<AccessRows, AccessState>(
            ConfigGroup.Access,
            (read, ct) => AccessStateLoader.LoadAsync(read.Db, ct),
            (rows, previous) => AccessState.Build(rows, (previous?.Version ?? 0) + 1))
        .AddConfigReaction<AccessState>(sp =>
        {
            var recheck = sp.GetRequiredService<IAdminPermissionRecheckNotifier>();
            var changes = sp.GetRequiredService<DeviceAccessChangeSource>();
            return (_, _) =>
            {
                recheck.Request();
                changes.Raise();
                return Task.CompletedTask;
            };
        });
}
