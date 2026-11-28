using Reeve.PluginAbstractions;

namespace PluginWithBareFactory;

/// <summary>An <see cref="IPluginFactory"/> with no <see cref="IPluginRegistration"/> anywhere in the
/// assembly, so all install/boot lanes must refuse it identically.</summary>
public sealed class BareFactory : IPluginFactory
{
    public string PluginTypeId => "bare-factory";
    public string DisplayName => "Bare Factory";
    public string Description => "A factory exported without an IPluginRegistration wrapper (test fixture).";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}

/// <summary>A second <see cref="IPluginFactory"/> with no parameterless constructor, so it can't be
/// reached by an activation scan — only a registration can hand it out.</summary>
public sealed class NotActivatableFactory(string id) : IPluginFactory
{
    public string PluginTypeId => id;
    public string DisplayName => id;
    public string Description => "Not activatable by the discovery scan (test fixture).";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
