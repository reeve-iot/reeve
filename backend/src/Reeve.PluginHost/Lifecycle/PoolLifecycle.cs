namespace Reeve.PluginHost.Lifecycle;

internal sealed record PoolLifecycle(IInstanceRuntime Instances, IInstanceSpecs Specs, string Build, string PoolId = "");
