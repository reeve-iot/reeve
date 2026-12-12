using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Secrets;

public interface ISecretReferenceRefreshService
{
    Task<bool> RefreshAcrossClusterAsync(CancellationToken cancellationToken = default);
}

public interface ISecretRefreshHost
{
    Task<IReadOnlySet<string>> GetReferencedSecretsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<SecretReferenceOccurrence>> GetSecretReferenceOccurrencesAsync(CancellationToken cancellationToken);
    Task RestartInstancesUsingAsync(IReadOnlySet<string> references, CancellationToken cancellationToken);
}

public sealed record SecretReferenceOccurrence(string Reference, string OwnerType, string Owner, string Path);

public sealed class SecretReferenceRefreshService : IOwnedJob, ISecretReferenceRefreshService, IDisposable
{
    public const string Key = "secret-reference-refresh";

    private readonly CachedSecretResolver resolver;
    private readonly IClusterBus bus;
    private readonly ISecretRefreshHost host;
    private readonly IOptionsMonitor<SecretReferenceOptions> options;
    private readonly ILogger<SecretReferenceRefreshService> logger;
    private readonly IReplicaIdentity replicaIdentity;
    private readonly TimeProvider timeProvider;
    private readonly SecretDiagnosticsSnapshot diagnostics;
    private readonly IDisposable requestedSubscription;
    private readonly IDisposable candidatesSubscription;
    private readonly HashSet<string> pendingRestart = new(StringComparer.Ordinal);
    private volatile Tenure? tenure;

    public SecretReferenceRefreshService(CachedSecretResolver resolver, IClusterBus bus, ISecretRefreshHost host,
        IOptionsMonitor<SecretReferenceOptions> options,
        ILogger<SecretReferenceRefreshService> logger, IReplicaIdentity replicaIdentity, TimeProvider timeProvider,
        SecretDiagnosticsSnapshot diagnostics)
    {
        this.diagnostics = diagnostics;
        this.resolver = resolver;
        this.bus = bus;
        this.host = host;
        this.options = options;
        this.logger = logger;
        this.replicaIdentity = replicaIdentity;
        this.timeProvider = timeProvider;
        requestedSubscription = bus.Subscribe<ClusterSignal>(ClusterChannels.SecretRefreshRequested,
            (_, _) =>
            {
                _ = tenure?.Request();
                return Task.CompletedTask;
            });
        candidatesSubscription = bus.Subscribe<SecretRefreshCandidateMessage>(ClusterChannels.SecretRefreshCandidates,
            (message, ct) => string.Equals(message.OriginReplicaId, replicaIdentity.ReplicaId, StringComparison.Ordinal)
                ? Task.CompletedTask
                : ApplyIsolatedAsync(SecretRefreshEvent.CandidatesReceived, SecretRefreshRole.Peer, message.References, ct),
            ct => ApplyIsolatedAsync(SecretRefreshEvent.BusReconcile, SecretRefreshRole.Peer, null, ct));
    }

    public async Task<bool> RefreshAcrossClusterAsync(CancellationToken cancellationToken = default)
    {
        if (tenure is { } owner)
            return await owner.Request().WaitAsync(cancellationToken).ConfigureAwait(false);
        await ApplyAsync(SecretRefreshEvent.ExplicitRequest, SecretRefreshRole.Peer, null, null, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        var session = new Tenure(context);
        tenure = session;
        try
        {
            var firstPass = true;
            while (!stop.IsCancellationRequested)
            {
                var interval = TimeSpan.FromSeconds(Math.Clamp(options.CurrentValue.RefreshIntervalSeconds, 30, 86400));
                var refreshEvent = firstPass ? SecretRefreshEvent.IntervalTick : SecretRefreshEvent.RequestReceived;
                if (!firstPass)
                {
                    try { await session.Woken.WaitAsync(interval, timeProvider, stop).ConfigureAwait(false); }
                    catch (TimeoutException) { refreshEvent = SecretRefreshEvent.IntervalTick; }
                }
                firstPass = false;
                var waiting = session.Take();
                var applied = false;
                try
                {
                    await PassAsync(refreshEvent, session, stop).ConfigureAwait(false);
                    applied = true;
                }
                finally { waiting?.TrySetResult(applied); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (OwnershipLostException) { }
        finally
        {
#pragma warning disable CS0420 // a volatile field passed by ref to CompareExchange is the intended use
            Interlocked.CompareExchange(ref tenure, null, session);
#pragma warning restore CS0420
            session.Close();
        }
    }

    private async Task PassAsync(SecretRefreshEvent refreshEvent, Tenure session, CancellationToken stop)
    {
        try { await ApplyAsync(refreshEvent, SecretRefreshRole.Leader, null, session.Context.EnsureOwner, stop).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (OwnershipLostException) { throw; }
        catch (Exception ex) { logger.LogError(ex, "Secret reference refresh pass failed; the next pass will retry."); }
    }

    private async Task ApplyIsolatedAsync(SecretRefreshEvent refreshEvent, SecretRefreshRole role,
        IReadOnlyList<string>? candidates, CancellationToken ct)
    {
        try { await ApplyAsync(refreshEvent, role, candidates, null, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogError(ex, "Secret reference refresh for {Event} failed; the next one will retry.", refreshEvent); }
    }

    private async Task ApplyAsync(SecretRefreshEvent refreshEvent, SecretRefreshRole role,
        IReadOnlyList<string>? candidates, Action? ensureOwner, CancellationToken ct)
    {
        var action = SecretRefreshStateMachine.Decide(refreshEvent, role);
        SecretRefreshResult? result = null;
        switch (action.Reads)
        {
            case SecretRefreshReadSet.DatabaseReferences:
            {
                var references = await host.GetReferencedSecretsAsync(ct).ConfigureAwait(false);
                resolver.RetainReferences(references);
                result = await resolver.RefreshAsync(references, ensureOwner, ct).ConfigureAwait(false);
                await RecordScanAsync(references, result, ensureOwner, ct).ConfigureAwait(false);
                break;
            }
            case SecretRefreshReadSet.HeldCandidates:
            {
                resolver.RetainReferences(await host.GetReferencedSecretsAsync(ct).ConfigureAwait(false));
                var held = (candidates ?? []).Where(reference => resolver.TryGetCachedValue(reference, out _)).ToArray();
                result = await resolver.RefreshAsync(held, ct).ConfigureAwait(false);
                break;
            }
            case SecretRefreshReadSet.LocalCache:
                result = await resolver.RefreshAsync(ct).ConfigureAwait(false);
                break;
        }
        if (result is not null)
        {
            if (action.RestartsChangedLocalInstances) AddPendingRestart(result.ChangedReferences);
            if (action.RestartsChangedLocalInstances) await RestartPendingAsync(ct).ConfigureAwait(false);
            if (action.PublishesCandidates)
                await bus.PublishAsync(ClusterChannels.SecretRefreshCandidates,
                    new SecretRefreshCandidateMessage(
                        result.ChangedReferences.Concat(result.UnverifiedReferences).Distinct(StringComparer.Ordinal).ToArray(),
                        replicaIdentity.ReplicaId), ct).ConfigureAwait(false);
        }
        if (action.PublishesRequest)
            await bus.PublishAsync(ClusterChannels.SecretRefreshRequested, new ClusterSignal(), ct).ConfigureAwait(false);
    }

    private async Task RecordScanAsync(IReadOnlySet<string> refreshed, SecretRefreshResult result, Action? ensureOwner, CancellationToken ct)
    {
        try
        {
            var occurrences = await host.GetSecretReferenceOccurrencesAsync(ct).ConfigureAwait(false);
            var failed = result.FailedReferences.Select(item => item.Reference).ToHashSet(StringComparer.Ordinal);
            foreach (var reference in occurrences.Select(item => item.Reference).Distinct(StringComparer.Ordinal).Where(item => !refreshed.Contains(item)))
            {
                try
                {
                    ensureOwner?.Invoke();
                    _ = await resolver.ResolveUncachedAsync(reference, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (OwnershipLostException) { throw; }
                catch (Exception) { failed.Add(reference); }
            }
            diagnostics.RecordScan(occurrences.Count(item => failed.Contains(item.Reference)), timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OwnershipLostException) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "The unresolved secret reference count was not updated by this refresh pass."); }
    }

    private void AddPendingRestart(IReadOnlyList<string> references)
    {
        lock (pendingRestart) pendingRestart.UnionWith(references);
    }

    private async Task RestartPendingAsync(CancellationToken ct)
    {
        HashSet<string> claimed;
        lock (pendingRestart)
        {
            claimed = [.. pendingRestart];
            pendingRestart.Clear();
        }
        if (claimed.Count == 0) return;
        try { await host.RestartInstancesUsingAsync(claimed, ct).ConfigureAwait(false); }
        catch
        {
            lock (pendingRestart) pendingRestart.UnionWith(claimed);
            throw;
        }
    }

    public void Dispose()
    {
        requestedSubscription.Dispose();
        candidatesSubscription.Dispose();
    }

    private sealed class Tenure(OwnedContext context)
    {
        private readonly Lock sync = new();
        private TaskCompletionSource<bool>? waiting;
        private TaskCompletionSource woken = NewSignal();
        private bool closed;

        public OwnedContext Context { get; } = context;

        public Task Woken
        {
            get
            {
                lock (sync) return woken.Task;
            }
        }

        public Task<bool> Request()
        {
            lock (sync)
            {
                if (closed) return Task.FromResult(false);
                waiting ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                woken.TrySetResult();
                return waiting.Task;
            }
        }

        public TaskCompletionSource<bool>? Take()
        {
            lock (sync)
            {
                var batch = waiting;
                waiting = null;
                woken = NewSignal();
                return batch;
            }
        }

        public void Close()
        {
            lock (sync)
            {
                closed = true;
                waiting?.TrySetResult(false);
                waiting = null;
            }
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public sealed class ScopedSecretRefreshHost(IServiceScopeFactory scopes,
    ILogger<ScopedSecretRefreshHost> logger, IConfiguration configuration) : ISecretRefreshHost
{
    public async Task<IReadOnlySet<string>> GetReferencedSecretsAsync(CancellationToken cancellationToken) =>
        CollectRefreshReferences(await GetSecretReferenceOccurrencesAsync(includeStartupSettings: false, ct: cancellationToken).ConfigureAwait(false));

    public static IReadOnlySet<string> CollectRefreshReferences(IEnumerable<SecretReferenceOccurrence> occurrences) =>
        occurrences.Where(item => item.OwnerType != "setting")
            .Select(item => item.Reference).ToHashSet(StringComparer.Ordinal);

    public Task<IReadOnlyList<SecretReferenceOccurrence>> GetSecretReferenceOccurrencesAsync(CancellationToken cancellationToken) =>
        GetSecretReferenceOccurrencesAsync(includeStartupSettings: true, ct: cancellationToken);

    private async Task<IReadOnlyList<SecretReferenceOccurrence>> GetSecretReferenceOccurrencesAsync(bool includeStartupSettings, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();
        var registry = scope.ServiceProvider.GetRequiredService<PluginRegistry>();
        var instances = await db.PluginInstances.AsNoTracking()
            .Select(row => new { row.Id, row.PluginTypeId, row.SensitiveFieldNamesJson }).ToArrayAsync(ct).ConfigureAwait(false);
        var found = new List<SecretReferenceOccurrence>();
        foreach (var row in instances)
        {
            var fieldSet = SecretBearingFields.Of(registry.Find(row.PluginTypeId)?.ConfigurationSchema,
                PluginSensitiveFields.Union(null, row.SensitiveFieldNamesJson));
            var config = await store.GetRawInstanceConfigAsync(row.Id, ct).ConfigureAwait(false);
            foreach (var pair in config)
                if (fieldSet.Allows(pair.Key) && SecretReferenceParser.IsReference(pair.Value))
                    found.Add(new(pair.Value[4..], "plugin-instance", row.Id.ToString(), pair.Key));
        }
        var workloads = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>();
        var workloadInstances = await workloads.ListAllAsync(ct).ConfigureAwait(false);
        var pluginTypeByInstance = instances.ToDictionary(row => row.Id, row => row.PluginTypeId);
        var pluginTypes = workloadInstances.Select(row => pluginTypeByInstance.GetValueOrDefault(row.GroupInstanceId))
            .Where(type => type is not null).Distinct(StringComparer.Ordinal).ToArray();
        var installations = await db.PluginInstallations.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var passwordNamesByType = ReadPasswordNamesByType(installations, pluginTypes);
        foreach (var instance in workloadInstances)
            CollectWorkloadInstanceReferences(instance, pluginTypeByInstance, passwordNamesByType, found);
        if (includeStartupSettings) found.AddRange(CollectSettingReferences(configuration));
        return found;
    }

    private Dictionary<string, IReadOnlySet<string>?> ReadPasswordNamesByType(
        IReadOnlyList<Reeve.Domain.Entities.PluginInstallation> installations, IEnumerable<string?> pluginTypes)
    {
        var passwordNamesByType = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.Ordinal);
        foreach (var pluginType in pluginTypes)
        {
            var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(installations, pluginType!);
            if (installation is null || installation.ArtifactManifestJson is null) continue;
            var names = ReadWorkloadPasswordNames(installation.ArtifactManifestJson);
            if (names is null)
                logger.LogWarning("Secret refresh is collecting all workload references for plugin type {PluginTypeId}: its artifact manifest is malformed.", pluginType);
            else
                passwordNamesByType[pluginType!] = names;
        }
        return passwordNamesByType;
    }

    private static void CollectWorkloadInstanceReferences(
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance instance,
        Dictionary<Guid, string> pluginTypeByInstance,
        Dictionary<string, IReadOnlySet<string>?> passwordNamesByType,
        List<SecretReferenceOccurrence> found)
    {
        IReadOnlySet<string>? passwordNames = null;
        var manifestKnown = pluginTypeByInstance.TryGetValue(instance.GroupInstanceId, out var pluginType)
            && passwordNamesByType.TryGetValue(pluginType, out passwordNames);
        foreach (var (name, value) in instance.GetResolvedParameters())
            if (ShouldRefreshWorkloadParameter(name, manifestKnown, passwordNames)
                && value is not null && SecretReferenceParser.IsReference(value))
                found.Add(new(value[4..], "workload", instance.Id.ToString(), name));
    }

    internal static IReadOnlyList<SecretReferenceOccurrence> CollectSettingReferences(IConfiguration configuration) =>
        configuration.AsEnumerable()
            .Where(pair => pair.Key.EndsWith("_REF", StringComparison.OrdinalIgnoreCase)
                && Reeve.Application.Secrets.SecretSettingNames.IsKnown(pair.Key[..^4].Replace("__", ":", StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => new SecretReferenceOccurrence(
                pair.Value!.StartsWith("ref:", StringComparison.Ordinal) ? pair.Value[4..] : pair.Value,
                "setting", "deployment", pair.Key[..^4]))
            .ToArray();

    internal static IReadOnlySet<string>? ReadWorkloadPasswordNames(string manifestJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(manifestJson);
            if (!TryGetWorkloadsArray(document.RootElement, out var workloads)) return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var workload in workloads.EnumerateArray())
            {
                if (!TryAddPasswordParameterNames(workload, names)) return null;
            }
            return names;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static bool TryGetWorkloadsArray(System.Text.Json.JsonElement root, out System.Text.Json.JsonElement workloads)
    {
        workloads = default;
        return root.ValueKind == System.Text.Json.JsonValueKind.Object
            && root.TryGetProperty("deployment", out var deployment)
            && deployment.ValueKind == System.Text.Json.JsonValueKind.Object
            && deployment.TryGetProperty("workloads", out workloads)
            && workloads.ValueKind == System.Text.Json.JsonValueKind.Array;
    }

    private static bool TryAddPasswordParameterNames(System.Text.Json.JsonElement workload, HashSet<string> names)
    {
        if (workload.ValueKind != System.Text.Json.JsonValueKind.Object
            || !workload.TryGetProperty("parameters", out var parameters)) return true;
        if (parameters.ValueKind != System.Text.Json.JsonValueKind.Array) return false;
        foreach (var parameter in parameters.EnumerateArray())
        {
            if (parameter.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (!parameter.TryGetProperty("type", out var type) || !parameter.TryGetProperty("name", out var name)) continue;
            if (type.ValueKind != System.Text.Json.JsonValueKind.String || name.ValueKind != System.Text.Json.JsonValueKind.String) return false;
            if (string.Equals(type.GetString(), "password", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(name.GetString())) names.Add(name.GetString()!);
        }
        return true;
    }

    internal static bool ShouldRefreshWorkloadParameter(string name, bool manifestKnown, IReadOnlySet<string>? passwordNames) =>
        !manifestKnown || passwordNames?.Contains(name) == true;

    public async Task RestartInstancesUsingAsync(IReadOnlySet<string> references, CancellationToken cancellationToken)
    {
        if (references.Count == 0) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();
        var manager = scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>();
        var changed = references.Select(value => "ref:" + value).ToHashSet(StringComparer.Ordinal);
        var rows = await db.PluginInstances.AsNoTracking().Where(row => row.IsEnabled)
            .Select(row => row.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in rows)
        {
            var raw = await store.GetRawInstanceConfigAsync(id, cancellationToken).ConfigureAwait(false);
            if (!raw.Values.Any(changed.Contains)) continue;
            try { await manager.RestartInstanceAsync(id, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogError(ex, "Secret rotation restart failed for plugin instance {InstanceId}; continuing the pass.", id); }
        }
    }

}
