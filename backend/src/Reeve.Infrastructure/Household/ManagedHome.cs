using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Globalization;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Household.Reconciling;

namespace Reeve.Infrastructure.Household;

public sealed class ManagedHomeOptions
{
    public const string SectionName = "Home";

    public string? Name { get; set; }

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    public double? RadiusMeters { get; set; }

    public string? TimeZoneId { get; set; }

    public string? Locale { get; set; }

    public string? Currency { get; set; }
}

public static partial class ManagedHome
{
    public const int MaxNameLength = 200;

    public const int MaxTimeZoneLength = 64;

    public const int MaxLocaleLength = 16;

    public const double DefaultRadiusMeters = 100;

    public const double MinRadiusMeters = 1;

    public const double MaxRadiusMeters = 100000;

    public static ManagedFeatureBinding<ManagedHomeOptions, HomeConfig> Binding { get; } = new(
        ManagedHomeOptions.SectionName,
        Validate,
        Build,
        Changed,
        (section, _) => section.Get<ManagedHomeOptions>() ?? new ManagedHomeOptions());

    public static IServiceCollection AddHomeFeatureConfig(this IServiceCollection services, IConfiguration configuration)
    {
        return services.AddFeatureConfig(FeatureKeys.Home, configuration, Binding);
    }

    public static IReadOnlyList<string> Validate(ManagedHomeOptions options)
    {
        var problems = new List<string>();
        AddIdentityProblems(options, problems);
        AddLocationProblems(options, problems);
        AddFormattingProblems(options, problems);
        return problems;
    }

    private static void AddIdentityProblems(ManagedHomeOptions options, List<string> problems)
    {
        var name = options.Name?.Trim();
        if (string.IsNullOrEmpty(name)) problems.Add("Name is required");
        else if (name.Length > MaxNameLength) problems.Add($"Name is longer than {MaxNameLength} characters");

        var timeZone = options.TimeZoneId?.Trim();
        if (string.IsNullOrEmpty(timeZone)) problems.Add("TimeZoneId is required");
        else if (timeZone.Length > MaxTimeZoneLength || !IsKnownTimeZone(timeZone))
            problems.Add("TimeZoneId is not a recognized IANA or Windows time zone identifier");
    }

    private static void AddLocationProblems(ManagedHomeOptions options, List<string> problems)
    {
        if ((options.Latitude is null) != (options.Longitude is null))
            problems.Add(options.Latitude is null ? "Latitude is required when Longitude is set" : "Longitude is required when Latitude is set");
        if (options.Latitude is { } latitude && !(double.IsFinite(latitude) && latitude is >= -90 and <= 90))
            problems.Add("Latitude must be between -90 and 90 degrees");
        if (options.Longitude is { } longitude && !(double.IsFinite(longitude) && longitude is >= -180 and <= 180))
            problems.Add("Longitude must be between -180 and 180 degrees");
        if (options.RadiusMeters is { } radius && !(double.IsFinite(radius) && radius is >= MinRadiusMeters and <= MaxRadiusMeters))
            problems.Add($"RadiusMeters must be between {MinRadiusMeters:0} and {MaxRadiusMeters:0}");
    }

    private static void AddFormattingProblems(ManagedHomeOptions options, List<string> problems)
    {
        var locale = options.Locale?.Trim();
        if (!string.IsNullOrEmpty(locale) && (locale.Length > MaxLocaleLength || !IsKnownLocale(locale)))
            problems.Add("Locale is not a recognized BCP-47 language tag");

        var currency = options.Currency?.Trim();
        if (!string.IsNullOrEmpty(currency) && !CurrencyCodes.IsValid(currency))
            problems.Add("Currency must be a 3-letter uppercase ISO 4217 currency code");
    }

    public static HomeConfig Build(ManagedHomeOptions options) => new(
        options.Name!.Trim(),
        options.Latitude,
        options.Longitude,
        options.RadiusMeters ?? DefaultRadiusMeters,
        options.TimeZoneId!.Trim(),
        string.IsNullOrWhiteSpace(options.Locale) ? null : options.Locale.Trim(),
        string.IsNullOrWhiteSpace(options.Currency) ? null : options.Currency.Trim());

    private static Func<IServiceProvider, Action<HomeConfig>> Changed => services =>
    {
        var provider = services.GetRequiredService<HomeConfigProvider>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger($"Reeve.Managed.{FeatureKeys.Home}");
        return config =>
        {
            provider.Install(config);
            LogManagedHomeDeclared(
                logger, config.Name, config.TimeZoneId, config.Locale ?? "none", config.Currency ?? "none", config.RadiusMeters,
                config.Latitude is null ? "no location" : "a location");
        };
    };

    private static bool IsKnownTimeZone(string id)
    {
        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static bool IsKnownLocale(string tag)
    {
        try
        {
            CultureInfo.GetCultureInfo(tag, predefinedOnly: true);
            return true;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The managed home declares the name {Name}, time zone {TimeZoneId}, locale {Locale}, currency {Currency}, a geofence radius of {RadiusMeters} m and {Location}.")]
    private static partial void LogManagedHomeDeclared(ILogger logger, string name, string timeZoneId, string locale, string currency, double radiusMeters, string location);
}
