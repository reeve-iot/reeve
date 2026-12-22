using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Tests.Shared;

internal sealed class SettableConfigView<TState>(TState? state = null) : IConfigView<TState>
    where TState : class
{
    private TState? state = state;

    public event Action? Changed;

    public TState? TryGet() => state;

    public void Set(TState? next)
    {
        state = next;
        Changed?.Invoke();
    }
}

internal static class EmptyDatabaseConfigViews
{
    public static IServiceCollection AddEmptyDatabaseConfigViews(this IServiceCollection services) => services
        .AddSingleton<IConfigView<EgressAllowlistSnapshot>>(new SettableConfigView<EgressAllowlistSnapshot>(EgressAllowlistSnapshot.Empty))
        .AddSingleton<IConfigView<HomeConfig>>(new SettableConfigView<HomeConfig>(HomeConfigGroup.Unset))
        .AddSingleton<IConfigView<ObjectStorageConfig>>(new SettableConfigView<ObjectStorageConfig>(ObjectStorageProviderCatalog.Compose([])))
        .AddSingleton<IConfigView<UtilityMeterState>>(new SettableConfigView<UtilityMeterState>(
            new UtilityMeterState(FrozenSet<(Guid, string)>.Empty)));
}
