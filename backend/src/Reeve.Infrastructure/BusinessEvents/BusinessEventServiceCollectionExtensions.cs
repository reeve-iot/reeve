using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using Orleans.Metadata;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.BusinessEvents;

internal static class BusinessEventServiceCollectionExtensions
{
    public static IServiceCollection AddBusinessEvents(this IServiceCollection services)
    {
        services.AddSingleton<BusinessEventRegistry>();
        services.AddBackendSiloService<BusinessEventRegistry>();
        services.AddSingleton<BusinessEventInbox>();
        services.AddBackendSiloService<BusinessEventInbox>();
        services.AddSingleton<DirectBusinessEventSender>();
        services.AddScoped<StuckEventAlerts>();
        services.AddSingleton<IBusinessEvents, BusinessEventRaiser>();
        services.AddSingleton<IWriterChangeFollower, BusinessEventWaker>();
        services.AddHomeSingleton<IBusinessEventDispatcher>();
        services.AddBackendSiloExtension(BusinessEventChannel.Add);
        return services;
    }

    public static IServiceCollection AddBusinessEvent<TEvent>(this IServiceCollection services, string name)
        where TEvent : class =>
        services.AddSingleton(new BusinessEventType(typeof(TEvent), name, BusinessEventDelivery.Stored));

    public static IServiceCollection AddDirectBusinessEvent<TEvent>(this IServiceCollection services, string name)
        where TEvent : class =>
        services.AddSingleton(new BusinessEventType(typeof(TEvent), name, BusinessEventDelivery.Direct));

    public static IServiceCollection AddFollower<TDomainGrain, TEvent, THandler>(this IServiceCollection services)
        where TDomainGrain : FollowerGrain
        where TEvent : class
        where THandler : class, IFollow<TEvent>
    {
        services.TryAddScoped<THandler>();
        return services.AddSingleton(new BusinessEventFollower(
            DomainOf(typeof(TDomainGrain)),
            typeof(TEvent),
            (scope, context, payload, ct) =>
                scope.GetRequiredService<THandler>().HandleAsync(BusinessEventRegistry.Read<TEvent>(payload), context, ct)));
    }

    private static string DomainOf(Type grain) =>
        grain.GetCustomAttribute<GrainTypeAttribute>() is IGrainTypeProviderAttribute named
            ? named.GetGrainType(null!, grain).ToString()!
            : throw new InvalidOperationException(
                $"{grain.Name} needs a [GrainType] attribute: its domain name is stored in receipts and must not follow the class name.");
}
