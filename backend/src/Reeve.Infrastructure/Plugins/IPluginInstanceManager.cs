using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Onboarding;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstanceManager
{
    Task WhenStartedAsync(Guid instanceId, string pluginTypeId, CancellationToken cancellationToken) => Task.CompletedTask;

    Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> WhenSupervisedRunsAsync(Guid instanceId, string version, CancellationToken cancellationToken) =>
        Task.FromResult<Reeve.Infrastructure.Plugins.Runtime.CallResult>(new Reeve.Infrastructure.Plugins.Runtime.CallResult.NotApplicable());

    Task StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken);
    Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> StartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken);
    Task StopInstanceAsync(Guid instanceId, CancellationToken cancellationToken);
    Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> StopInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken);
    Task RestartInstanceAsync(Guid instanceId, CancellationToken cancellationToken);
    Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> RestartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken);
    ValueTask<IAsyncDisposable> BeginSwapAsync(IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken);
    Task ReloadPluginInstanceAsync(Guid instanceId, CancellationToken cancellationToken);
    Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> ReloadPluginInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken);

    Task ForgetInstanceAsync(Guid instanceId, CancellationToken cancellationToken) => Task.CompletedTask;

    bool IsInstanceRunning(Guid instanceId);
    IInputPlugin? GetInputPlugin(Guid instanceId);
    IDeviceEventSink? GetDeviceEventSink(Guid instanceId);
    IOutputPlugin? GetOutputPlugin(Guid instanceId);
    IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins();

    IReadOnlyCollection<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> GetPeerCallableInstances();


    string? GetLoadedAssemblyPath(Guid instanceId) => null;

    IReadOnlyCollection<IDiscoveryProvider> GetDiscoveryProviders();

    IReadOnlyCollection<IDeviceOnboardingProvider> GetOnboardingProviders()
        => Array.Empty<IDeviceOnboardingProvider>();

    PluginHealthReport GetHealth(Guid instanceId);
    PluginRuntimeHealthSnapshot GetHealthSnapshot(Guid instanceId);
    string? GetPluginTypeId(Guid instanceId);

    Task<string?> GetPluginTypeIdAsync(Guid instanceId, CancellationToken ct = default);

    IReadOnlyCollection<Guid> GetRunningInstanceIds(string pluginTypeId);

    Task StopAllAsync(CancellationToken cancellationToken);

    string? GetLoadedAssemblySha(string assemblyPath);

    IEnumerable<string> GetLoadedAssemblyPaths();

    void MarkRequiresRestart(Guid instanceId, string? reason);

    string? GetRequiresRestart(Guid instanceId);

    void MarkHostUpgradeRequired(Guid instanceId, string? reason);

    string? GetHostUpgradeRequired(Guid instanceId);

    void MarkArtifactRejected(Guid instanceId, string? reason);

    string? GetArtifactRejected(Guid instanceId);

    void ClearRemedy(Guid instanceId);

    IReevePlugin? GetPlugin(Guid instanceId);

    IReevePlugin? GetLoadedPlugin(Guid instanceId) => GetPlugin(instanceId);

    IReevePlugin? GetLoadedOrRemotePlugin(Guid instanceId) => GetLoadedPlugin(instanceId);

    bool IsSupervised(Guid instanceId) => false;

    bool IsSingleCopy(Guid instanceId) => false;

    PluginIncarnation? GetPluginIncarnation(Guid instanceId);

    Reeve.PluginAbstractions.Repairs.IRepairFlowFactory? GetRepairFlowFactory(Guid instanceId);

    IHttpEndpointPlugin? GetRunningEndpointPlugin(string pluginTypeId);

    bool IsPermissionGranted(Guid instanceId, string permission) => false;
}

public readonly record struct PluginIncarnation(IReevePlugin Plugin, long Number);
