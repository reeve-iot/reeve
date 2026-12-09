using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

internal sealed class WidgetSection
{
    public int? Limit { get; set; }
}

internal sealed record WidgetConfig(int Limit);

internal sealed record GadgetConfig(int Limit);

internal sealed class EmptyConfigView<TState> : IConfigView<TState>
    where TState : class
{
    public TState? TryGet() => null;
}

internal sealed class ManagedHarness : IDisposable
{
    public const string Feature = "widget";

    private readonly string directory = Directory.CreateTempSubdirectory("reeve-managed-").FullName;

    public FakeTimeProvider Time { get; } = new();

    public List<WidgetConfig> Applied { get; } = [];

    public ManagedDirectoryState State { get; private set; } = ManagedDirectoryState.None;

    public ConfigurationManager Configuration { get; private set; } = new();

    public ManagedSecretBindings Bindings { get; } = new();

    public ServiceProvider? Provider { get; private set; }

    public ManagedConfigurationReporter Reporter => Provider!.GetRequiredService<ManagedConfigurationReporter>();

    public ManagedConfigurationError? Error => Reporter.Open.SingleOrDefault();

    public Action? OnBind { get; set; }

    public Func<WidgetConfig, string?>? Refusal { get; set; }

    public Func<WidgetConfig, string?>? Deferral { get; set; }

    public Func<WidgetConfig, string?>? Failure { get; set; }

    public IFeatureConfig<WidgetConfig> Config => Provider!.GetRequiredService<IFeatureConfig<WidgetConfig>>();

    public string Directory_ => directory;

    public ManagedFeatureBinding<WidgetSection, WidgetConfig> Binding { get; } = new(
        "Widget",
        section => section.Limit is > 0 ? [] : ["Limit must be positive"],
        section => new WidgetConfig(section.Limit!.Value),
        _ => _ => { },
        (section, _) => section.Get<WidgetSection>() ?? new WidgetSection());

    public void Write(string name, string json) => File.WriteAllText(Path.Combine(directory, name), json);

    public void Delete(string name) => File.Delete(Path.Combine(directory, name));

    public void Boot(bool useDirectory = true)
    {
        if (useDirectory)
        {
            Configuration["Managed:Directory"] = directory;
            State = Configuration.AddManagedDirectory(Time);
        }

        var applied = Applied;
        var binding = new ManagedFeatureBinding<WidgetSection, WidgetConfig>(
            Binding.Section, Binding.Validate, Binding.Build,
            _ => config =>
            {
                if (Refusal?.Invoke(config) is { } reason) throw new ManagedChangeRefusedException(reason);
                if (Failure?.Invoke(config) is { } failure) throw new InvalidOperationException(failure);
                if (Deferral?.Invoke(config) is { } busy) throw new ManagedChangeDeferredException(busy);
                applied.Add(config);
            },
            (section, _) =>
            {
                OnBind?.Invoke();
                return section.Get<WidgetSection>() ?? new WidgetSection();
            });
        Build(services => services.AddFeatureConfig(Feature, Configuration, binding));
    }

    public IReadOnlyList<ManagedConfigurationError> OpenErrors => Reporter.Open;

    public void BootTwoFeatures()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        var widget = new ManagedFeatureBinding<WidgetSection, WidgetConfig>(
            "Widget",
            section => section.Limit is > 0 ? [] : ["Limit must be positive"],
            section => new WidgetConfig(section.Limit!.Value),
            _ => _ => { },
            (section, _) => section.Get<WidgetSection>() ?? new WidgetSection());
        var gadget = new ManagedFeatureBinding<WidgetSection, GadgetConfig>(
            "Gadget",
            section => section.Limit is > 0 ? [] : ["Limit must be positive"],
            section => new GadgetConfig(section.Limit!.Value),
            _ => _ => { },
            (section, _) => section.Get<WidgetSection>() ?? new WidgetSection());
        Build(services =>
        {
            services.AddSingleton<IConfigView<GadgetConfig>>(new EmptyConfigView<GadgetConfig>());
            services.AddFeatureConfig(Feature, Configuration, widget);
            services.AddFeatureConfig("gadget", Configuration, gadget);
        });
    }

    public void BootEgress()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<EgressAllowlistProvider>();
            services.AddFeatureConfig(FeatureKeys.Egress, Configuration, ManagedEgress.Binding);
        });
    }

    public void BootObjectStorage()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<ObjectStorageProviderCatalog>();
            services.AddSingleton<ManagedObjectStorageApplier>();
            services.AddFeatureConfig(FeatureKeys.ObjectStorage, Configuration, ManagedObjectStorage.Binding);
        });
    }

    public ObjectStorageProviderCatalog Catalog => Provider!.GetRequiredService<ObjectStorageProviderCatalog>();

    public void BootTrustedKeys()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<Reeve.Application.Abstractions.IClusterBus, Reeve.Infrastructure.Tests.Cluster.FakeClusterBus>();
            services.AddTrustedKeys(Configuration);
        });
    }

    public Reeve.Application.Plugins.ITrustedKeysSource TrustedKeys =>
        Provider!.GetRequiredService<Reeve.Application.Plugins.ITrustedKeysSource>();

    public void BootIndexes()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<Reeve.Infrastructure.Observability.KnownSecretRegistry>();
            services.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(
                sp => sp.GetRequiredService<Reeve.Infrastructure.Observability.KnownSecretRegistry>());
            services.AddSingleton<Reeve.Infrastructure.Repositories.ManagedIndexesSignal>();
            services.AddSingleton<IConfigView<IndexesConfig>>(new EmptyConfigView<IndexesConfig>());
            services.AddFeatureConfig(
                FeatureKeys.Indexes, Configuration, Reeve.Infrastructure.Repositories.ManagedIndexes.CreateBinding(Configuration));
        });
    }

    public void BootPools()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<Reeve.Infrastructure.Observability.KnownSecretRegistry>();
            services.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(
                sp => sp.GetRequiredService<Reeve.Infrastructure.Observability.KnownSecretRegistry>());
            services.AddManagedPools(Configuration);
        });
    }

    public IFeatureConfig<Reeve.Infrastructure.Plugins.Pools.PoolsConfig> Pools =>
        Provider!.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Plugins.Pools.PoolsConfig>>();

    public IFeatureConfig<IndexesConfig> Indexes => Provider!.GetRequiredService<IFeatureConfig<IndexesConfig>>();

    public Reeve.Infrastructure.Observability.KnownSecretRegistry Secrets =>
        Provider!.GetRequiredService<Reeve.Infrastructure.Observability.KnownSecretRegistry>();

    public Reeve.Infrastructure.Repositories.ManagedIndexesSignal IndexesSignal =>
        Provider!.GetRequiredService<Reeve.Infrastructure.Repositories.ManagedIndexesSignal>();

    public void BootOidc()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<Reeve.Infrastructure.Observability.KnownSecretRegistry>();
            services.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(
                sp => sp.GetRequiredService<Reeve.Infrastructure.Observability.KnownSecretRegistry>());
            services.AddSingleton<Microsoft.Extensions.Caching.Memory.IMemoryCache>(
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            services.AddSingleton<Reeve.Infrastructure.Integrations.ManagedOidcLocalLogin>();
            services.AddSingleton<IConfigView<OidcConfig>>(new EmptyConfigView<OidcConfig>());
            services.AddFeatureConfig(FeatureKeys.Oidc, Configuration, Reeve.Infrastructure.Integrations.ManagedOidc.Binding);
        });
    }

    public IFeatureConfig<OidcConfig> Oidc => Provider!.GetRequiredService<IFeatureConfig<OidcConfig>>();

    public Microsoft.Extensions.Caching.Memory.IMemoryCache Cache => Provider!.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();

    public Reeve.Infrastructure.Integrations.ManagedOidcLocalLogin LocalLogin =>
        Provider!.GetRequiredService<Reeve.Infrastructure.Integrations.ManagedOidcLocalLogin>();

    public void BootHome()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<HomeConfigProvider>();
            services.AddFeatureConfig(FeatureKeys.Home, Configuration, ManagedHome.Binding);
        });
    }

    public void BootCapabilitiesAndHome()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<HomeConfigProvider>();
            services.AddDeploymentCapabilities(Configuration);
            services.AddFeatureConfig(FeatureKeys.Home, Configuration, ManagedHome.Binding);
        });
    }

    public void Restart(Action boot)
    {
        Provider?.Dispose();
        Configuration.Dispose();
        Configuration = new ConfigurationManager();
        boot();
    }

    public IReadOnlyList<ManagedConfigurationError> AwaitingRestart => Reporter.AwaitingRestart;

    public DeploymentCapabilities Capabilities => Provider!.GetRequiredService<DeploymentCapabilities>();

    public void BootMediaPlane()
    {
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        Build(services =>
        {
            services.AddSingleton<IConfigView<Reeve.Infrastructure.Cameras.MediaPlane.StoredMediaPlaneSwitches>>(
                new EmptyConfigView<Reeve.Infrastructure.Cameras.MediaPlane.StoredMediaPlaneSwitches>());
            services.AddFeatureConfig(FeatureKeys.MediaPlane, Configuration, Reeve.Infrastructure.Cameras.MediaPlane.ManagedMediaPlane.Binding);
        });
    }

    public IFeatureConfig<Reeve.Infrastructure.Cameras.MediaPlane.StoredMediaPlaneSwitches> MediaPlane =>
        Provider!.GetRequiredService<IFeatureConfig<Reeve.Infrastructure.Cameras.MediaPlane.StoredMediaPlaneSwitches>>();

    public IManagedFeatures ManagedFeatures => Provider!.GetRequiredService<IManagedFeatures>();

    public HomeConfigProvider HomeProvider => Provider!.GetRequiredService<HomeConfigProvider>();

    public EgressAllowlistProvider Egress => Provider!.GetRequiredService<EgressAllowlistProvider>();

    private void Build(Action<ServiceCollection> register)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(State);
        services.AddSingleton(Bindings);
        services.AddSingleton<IConfigView<WidgetConfig>>(new EmptyConfigView<WidgetConfig>());
        register(services);
        Provider = services.BuildServiceProvider();
    }

    public Task ValidateAsync() => StartupOptionsValidation.ValidateAsync(Provider!);

    public void Poll() => Time.Advance(ManagedDirectoryConfiguration.PollInterval);

    public void Dispose()
    {
        Provider?.Dispose();
        Configuration.Dispose();
        try { System.IO.Directory.Delete(directory, recursive: true); } catch (IOException) { }
    }
}
