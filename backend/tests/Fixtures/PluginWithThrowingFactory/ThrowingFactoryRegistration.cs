using Reeve.PluginAbstractions;

namespace PluginWithThrowingFactory;

/// <summary>A registration that hands out a factory whose id getter throws, so a lane that reads factories
/// after the assembly loaded meets plugin code that faults.</summary>
public sealed class ThrowingFactoryRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new ThrowingFactory()];
}

internal sealed class ThrowingFactory : IPluginFactory
{
    // Census and registration activation never read a factory's properties; the first reader is the
    // reserved-id check, so the throw lands in the load lane's post-load catch.
    public string PluginTypeId => throw new InvalidOperationException("Fixture: reading this factory's id throws.");

    public string DisplayName => "Throwing Factory";
    public string Description => "Fixture: reading its id throws (test fixture).";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}
