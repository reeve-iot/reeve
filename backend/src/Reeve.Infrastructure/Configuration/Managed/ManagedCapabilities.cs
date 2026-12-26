using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Features;

namespace Reeve.Infrastructure.Configuration.Managed;

public sealed class ManagedCapabilitiesOptions
{
    public const string SectionName = "Capabilities";

    public bool? CSharpScripting { get; set; }

    public bool? PluginInstall { get; set; }

    public bool? PrivilegedInstall { get; set; }

    public bool? CustomRepositories { get; set; }

    public bool? WorkloadOperations { get; set; }

    public bool? HostOperations { get; set; }

    public bool? AccountSelfService { get; set; }

    public bool? PersonalAccessTokens { get; set; }

    public bool? UserManagement { get; set; }

    public bool? SecretReveal { get; set; }

    public bool? DiagnosticLogs { get; set; }

    public bool? MatterPairing { get; set; }

    public bool? AuditLog { get; set; }
}

public sealed class DeploymentCapabilities : IDeploymentCapabilities
{
    private static readonly string[] SwitchNames = typeof(ManagedCapabilitiesOptions).GetProperties()
        .Where(property => property.PropertyType == typeof(bool?))
        .Select(property => property.Name)
        .ToArray();

    private readonly IReadOnlySet<string> switchedOff;

    private DeploymentCapabilities(IReadOnlySet<string> switchedOff, bool isManaged)
    {
        this.switchedOff = switchedOff;
        IsManaged = isManaged;
    }

    public static DeploymentCapabilities All { get; } = new(new HashSet<string>(StringComparer.Ordinal), isManaged: false);

    public static DeploymentCapabilities Off(params CapabilitySwitch[] switches) =>
        new(switches.Select(capability => capability.Name).ToHashSet(StringComparer.Ordinal), isManaged: true);

    public bool IsManaged { get; }

    public bool IsOn(CapabilitySwitch capability) => !switchedOff.Contains(capability.Name);

    public bool SwitchesAgreeWith(DeploymentCapabilities other) => switchedOff.SetEquals(other.switchedOff);

    public static DeploymentCapabilities Read(IConfiguration configuration)
    {
        if (!ManagedSections.IsPresent(configuration, ManagedCapabilitiesOptions.SectionName)) return All;
        var path = ManagedSections.PathOf(ManagedCapabilitiesOptions.SectionName);
        var declared = configuration.GetSection(path);
        if (declared.Value is { Length: > 0 })
            throw new ManagedConfigurationException(FeatureKeys.Capabilities, ManagedCapabilitiesOptions.SectionName,
                [$"{path} must be an object of settings"]);
        var snapshot = ManagedSections.Snapshot(configuration, ManagedCapabilitiesOptions.SectionName);
        var unknown = ManagedSections.UnknownKeys(typeof(ManagedCapabilitiesOptions), snapshot.Section);
        if (unknown.Count > 0)
            throw new ManagedConfigurationException(FeatureKeys.Capabilities, ManagedCapabilitiesOptions.SectionName,
                unknown.Select(key => $"{key} is not a setting of {path}").ToArray());
        var declaredKeys = snapshot.Section.GetChildren().Select(child => child.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();
        var off = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in SwitchNames.Where(declaredKeys.Contains))
        {
            if (!bool.TryParse(snapshot.Section[name], out var on))
                invalid.Add($"{name} must be true or false");
            else if (!on)
                off.Add(name);
        }

        if (invalid.Count > 0)
            throw new ManagedConfigurationException(FeatureKeys.Capabilities, ManagedCapabilitiesOptions.SectionName, invalid.ToArray());
        return new DeploymentCapabilities(off, isManaged: true);
    }
}

internal sealed class DeclaredCapabilities(ManagedConfigurationRoot root, ManagedDirectoryState directory, DeploymentCapabilities inForce)
    : IDeclaredCapabilities
{
    public IDeploymentCapabilities? AfterRestart
    {
        get
        {
            if (directory.Fault is not null) return null;
            DeploymentCapabilities declared;
            try
            {
                declared = DeploymentCapabilities.Read(root.Configuration);
            }
            catch (ManagedConfigurationException)
            {
                return null;
            }

            return declared.SwitchesAgreeWith(inForce) ? null : declared;
        }
    }
}

public static class DeploymentCapabilitiesServiceCollectionExtensions
{
    public static IServiceCollection AddDeploymentCapabilities(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddManagedSection(configuration, FeatureKeys.Capabilities, ManagedCapabilitiesOptions.SectionName);
        var capabilities = DeploymentCapabilities.Read(configuration);
        services.AddSingleton(capabilities);
        services.AddSingleton<IDeploymentCapabilities>(capabilities);
        services.AddSingleton<IDeclaredCapabilities>(sp => new DeclaredCapabilities(
            sp.GetRequiredService<ManagedConfigurationRoot>(), sp.GetRequiredService<ManagedDirectoryState>(), capabilities));
        if (capabilities.IsManaged)
            services.AddSingleton(new ManagedFeatureKey(FeatureKeys.Capabilities, ManagedCapabilitiesOptions.SectionName));
        return services;
    }
}
