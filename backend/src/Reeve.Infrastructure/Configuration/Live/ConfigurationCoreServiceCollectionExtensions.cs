using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.Configuration.Live;

public static class ConfigurationCoreServiceCollectionExtensions
{
    public static IServiceCollection AddConfigurationCore(this IServiceCollection services)
    {
        services.AddSingleton<ConfigurationDatabase>();
        services.AddSingleton<ChangeChannel>();
        services.AddSingleton<IChangeChannel>(sp => sp.GetRequiredService<ChangeChannel>());
        services.AddHostedService<ConfigHost>();
        return services;
    }

    public static IServiceCollection AddConfigSnapshot<TRows, TState>(
        this IServiceCollection services,
        ConfigGroup group,
        Func<ConfigurationRead, CancellationToken, Task<TRows>> load,
        Func<TRows, TState?, TState> build)
        where TState : class =>
        services.AddConfigSnapshot(group, load, _ => build);

    public static IServiceCollection AddConfigSnapshot<TRows, TState>(
        this IServiceCollection services,
        ConfigGroup group,
        Func<ConfigurationRead, CancellationToken, Task<TRows>> load,
        Func<IServiceProvider, Func<TRows, TState?, TState>> build)
        where TState : class =>
        services.AddSnapshot<TRows, TState>(
            group, database => (_, ct) => database.ReadAsync(load, ct), build);

    internal static IServiceCollection AddConfigSnapshot<TRows, TState>(
        this IServiceCollection services,
        ConfigGroup group,
        ConfigParts<TRows> parts,
        Func<TRows, TState?, TState> build)
        where TRows : class
        where TState : class =>
        services.AddSnapshot<TRows, TState>(
            group,
            database => new PartedLoad<TRows>(
                parts, (read, ct) => database.ReadAsync((snapshot, token) => read(snapshot.Db, token), ct)).LoadAsync,
            _ => build);

    public static IServiceCollection AddConfigReaction<TState>(
        this IServiceCollection services, Func<IServiceProvider, Func<TState, CancellationToken, Task>> react)
        where TState : class =>
        services.AddSingleton<IHostedService>(sp => new ConfigReaction<TState>(
            sp.GetRequiredService<IConfigView<TState>>(),
            react(sp),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ConfigReaction<TState>>>()));

    private static IServiceCollection AddSnapshot<TRows, TState>(
        this IServiceCollection services,
        ConfigGroup group,
        Func<ConfigurationDatabase, Func<IReadOnlySet<Type>?, CancellationToken, Task<TRows>>> load,
        Func<IServiceProvider, Func<TRows, TState?, TState>> build)
        where TState : class
    {
        services.AddSingleton(sp => new ConfigSnapshot<TRows, TState>(
            group,
            load(sp.GetRequiredService<ConfigurationDatabase>()),
            build(sp),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ConfigSnapshot<TRows, TState>>>()));
        services.AddSingleton<IConfigView<TState>>(sp => sp.GetRequiredService<ConfigSnapshot<TRows, TState>>());
        services.AddSingleton<IConfigSnapshot>(sp => sp.GetRequiredService<ConfigSnapshot<TRows, TState>>());
        return services;
    }
}
