namespace Reeve.PluginHost.Protocol.Plugins;

public sealed record PluginDeclaration(
    int SchemaVersion,
    PluginFactoryDescriptor? Factory,
    PluginPartsDescriptor Parts);
