using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Administration;
using Reeve.Application.Analytics;
using Reeve.Application.Dashboard;
using Reeve.Application.Devices;
using Reeve.Application.Geofences;
using Reeve.Application.Household;
using Reeve.Application.Integrations;
using Reeve.Application.Locations;
using Reeve.Application.Security;
using Reeve.Application.UserPreferences;
using Reeve.Application.Users;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Dashboard;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Geofences;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.UserPreferences;
using Reeve.Infrastructure.Users;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterHousehold(IServiceCollection services)
    {
        services.AddScoped<IHouseholdService, HouseholdService>();
        services.AddScoped<IDeviceAreaLabelService, DeviceAreaLabelService>();
        services.AddScoped<IAdministrationService, AdministrationService>();
        services.AddScoped<IEgressSecurityService, EgressSecurityService>();
    }

    private static void RegisterDashboards(IServiceCollection services)
    {
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddSingleton<IAnalyticsSourceSelector>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
            return new AnalyticsSourceSelector(TimeSpan.FromDays(options.RoutingThresholdDays));
        });
        services.AddScoped<DeviceTelemetryHourlyQueries>();
        services.AddScoped<IAnalyticsService, AnalyticsService>();
        services.AddScoped<IIntegrationService, IntegrationService>();
    }

    private static void RegisterGeofences(IServiceCollection services)
    {
        services.AddScoped<IGeofenceService, GeofenceService>();
    }

    private static void RegisterPeopleAndPlaces(IServiceCollection services)
    {
        services.AddScoped<IUserPresenceDeviceRemoval, Reeve.Infrastructure.Locations.UserPresenceDeviceRemoval>();
        services.AddBusinessEvent<Reeve.Infrastructure.Administration.UserRemoved>("users.removed");
        services.AddFollower<Reeve.Infrastructure.Devices.DevicesDomainGrain, Reeve.Infrastructure.Administration.UserRemoved,
            Reeve.Infrastructure.Devices.RemovedUserPresenceDevices>();
        services.AddFollower<Reeve.Infrastructure.Locations.LocationsDomainGrain, Reeve.Infrastructure.Administration.UserRemoved,
            Reeve.Infrastructure.Locations.RemovedUserGeofenceSignals>();
        services.AddScoped<IUserPreferencesService, UserPreferencesService>();
        services.AddScoped<IOnboardingService, OnboardingService>();
    }

    private static void RegisterUtilities(IServiceCollection services)
    {
        services.AddScoped<IMeterUseReader, MeterUseReader>();
        services.AddSingleton<IFormulaEngine, FormulaEngine>();
        services.AddSingleton<IScheduledCoefficientResolver, ScheduledCoefficientResolver>();
        services.AddScoped<ITariffEvaluationService, TariffEvaluationService>();
        services.AddScoped<IUtilityMeterService, UtilityMeterService>();
        services.AddScoped<IMeterSourceWriteGuard, PluginDeletionMeterSourceGuard>();
        services.AddSingleton<DeltaUsageMeterIndex>();
        services.AddScoped<ITariffService, TariffService>();
        services.AddScoped<UtilityDeviceAccessFilter>();
        services.AddScoped<IUtilityAggregationService, UtilityAggregationService>();
        services.AddScoped<IUtilityPreviewService, UtilityPreviewService>();
    }
}
