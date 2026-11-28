namespace Reeve.Application.Integrations;

public sealed class IntegrationConfigurationException(string message) : Exception(message)
{
}

public sealed class MatterBridgeCommandUnconfirmedException(string message) : Exception(message) { }

public sealed class MatterBridgeLinkBusyException(string message) : Exception(message) { }
