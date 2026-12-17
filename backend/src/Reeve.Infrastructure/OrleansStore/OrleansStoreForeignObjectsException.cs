using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.OrleansStore;

public sealed class OrleansStoreForeignObjectsException(string message)
    : InvalidOperationException(message), IDeploymentConfigurationRefusal;
