namespace Reeve.PluginPackaging.Declarations;

public sealed record PluginDeclaration(
    int SchemaVersion,
    PluginFactoryDescriptor? Factory,
    PluginPartsDescriptor Parts);
