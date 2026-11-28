using System.Collections.Concurrent;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.Managed;

public interface IManagedWorkloadSettings
{
    bool ProvidersManaged { get; }

    bool OrchestratorManaged { get; }

    Task<WorkloadOrchestratorSettings> ServedAsync(CancellationToken cancellationToken = default);

    string? NotServedReason(string feature);

    bool HeldBySnapshot(string feature);

    IDisposable ServeUnservedAsDefaults();

    IDisposable ServeActiveSnapshots(AppliedSnapshotState active);
}

public sealed class ManagedWorkloadSettingsSource(
    DatabaseWorkloadSettingsSource rows,
    Func<IConfigView<AppliedSnapshotState>> resolveView,
    IAppliedSnapshotActiveReader active,
    AppliedSnapshotUnmanageProgress unmanage,
    bool providersManaged,
    bool orchestratorManaged) : IWorkloadOrchestratorSettingsSource, IManagedWorkloadSettings, IWorkloadSettingsSnapshots
{
    private readonly Lazy<IConfigView<AppliedSnapshotState>> view = new(resolveView, LazyThreadSafetyMode.PublicationOnly);
    private readonly AsyncLocal<bool> unservedAsDefaults = new();
    private readonly AsyncLocal<AppliedSnapshotState?> knownActive = new();
    private readonly string[] undeclared = new[]
        {
            (Feature: FeatureKeys.WorkloadProviders, Managed: providersManaged),
            (Feature: FeatureKeys.WorkloadOrchestrator, Managed: orchestratorManaged),
        }
        .Where(item => !item.Managed).Select(item => item.Feature).ToArray();
    private readonly ConcurrentDictionary<(string Feature, DateTimeOffset At), Task> releases = new();
    private readonly ActiveRead beforeUnmanage = new();
    private readonly ActiveRead afterUnmanage = new();
    private volatile AppliedSnapshotState? lastServed;

    public bool ProvidersManaged { get; } = providersManaged;

    public bool OrchestratorManaged { get; } = orchestratorManaged;

    public WorkloadSettingsSnapshot? Loaded
    {
        get
        {
            if (rows.Loaded is not { } loaded || LoadedBasis() is not { } basis) return null;
            try
            {
                return Compose(loaded, basis);
            }
            catch (ManagedWorkloadSettingsNotServedException)
            {
                return null;
            }
        }
    }

    public async ValueTask<WorkloadOrchestratorSettings> GetAsync(CancellationToken cancellationToken = default) =>
        (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).Library;

    public async Task<WorkloadOrchestratorSettings> ServedAsync(CancellationToken cancellationToken = default) =>
        await GetAsync(cancellationToken).ConfigureAwait(false);

    public async Task<WorkloadSettingsSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        var basis = await BasisAsync(cancellationToken).ConfigureAwait(false);
        return Compose(await rows.SnapshotAsync(cancellationToken).ConfigureAwait(false), basis);
    }

    public IDisposable ServeUnservedAsDefaults()
    {
        var previous = unservedAsDefaults.Value;
        unservedAsDefaults.Value = true;
        return new Restore(() => unservedAsDefaults.Value = previous);
    }

    public IDisposable ServeActiveSnapshots(AppliedSnapshotState active)
    {
        var previous = knownActive.Value;
        knownActive.Value = active;
        return new Restore(() => knownActive.Value = previous);
    }

    public string? NotServedReason(string feature) => NotServedReason(feature, CurrentBasis());

    public bool HeldBySnapshot(string feature) => !Declares(feature) && SourceOf(feature, CurrentBasis()).FromSnapshot;

    public bool Serves(string feature, AppliedSnapshotVersionIdentity activation) =>
        view.Value.TryGet() is { } state
        && state.Features.TryGetValue(feature, out var installed)
        && installed.Record is not null
        && installed.Version == activation.Version
        && string.Equals(installed.Sha, activation.Sha, StringComparison.Ordinal);

    private Basis CurrentBasis()
    {
        if (knownActive.Value is { } known) return new Basis(null, null, known);
        return ServedView() is { } served ? new Basis(served, null, null) : new Basis(null, lastServed ?? UnmanageRead().Completed, null);
    }

    private Basis? LoadedBasis()
    {
        var basis = CurrentBasis();
        if (basis.Known is not null) return basis;
        if (basis.View is null && undeclared.Length > 0 && basis.Undeclared is null) return null;
        if ((basis.View ?? basis.Undeclared) is { } state && ReleasesOf(state).Any(key => !releases.TryGetValue(key, out var reload) || !reload.IsCompletedSuccessfully))
            return null;
        return basis;
    }

    private async Task<Basis> BasisAsync(CancellationToken cancellationToken)
    {
        if (knownActive.Value is { } known) return new Basis(null, null, known);
        var served = ServedView();
        var undeclaredState = served is null && undeclared.Length > 0
            ? lastServed ?? await UnmanageRead().ReadAsync(ReadUndeclaredAsync).WaitAsync(cancellationToken).ConfigureAwait(false)
            : null;
        if ((served ?? undeclaredState) is { } state)
        {
            foreach (var key in ReleasesOf(state))
                await ReloadAfterAsync(key).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new Basis(served, undeclaredState, null);
    }

    private AppliedSnapshotState? ServedView()
    {
        var served = view.Value.TryGet();
        if (served is not null) lastServed = served;
        return served;
    }

    private ActiveRead UnmanageRead() => unmanage.Ended.IsCompleted ? afterUnmanage : beforeUnmanage;

    private async Task<AppliedSnapshotState> ReadUndeclaredAsync()
    {
        var state = await active.ReadAsync(undeclared).ConfigureAwait(false);
        await rows.RefreshAsync().ConfigureAwait(false);
        return state;
    }

    private static IEnumerable<(string Feature, DateTimeOffset At)> ReleasesOf(AppliedSnapshotState state) =>
        state.Released
            .Where(item => item.Key is FeatureKeys.WorkloadProviders or FeatureKeys.WorkloadOrchestrator && !state.Features.ContainsKey(item.Key))
            .Select(item => (item.Key, item.Value));

    private Task ReloadAfterAsync((string Feature, DateTimeOffset At) release)
    {
        var reload = releases.GetOrAdd(release, _ => rows.RefreshAsync());
        if (!reload.IsFaulted && !reload.IsCanceled) return reload;
        releases.TryRemove(new KeyValuePair<(string, DateTimeOffset), Task>(release, reload));
        return releases.GetOrAdd(release, _ => rows.RefreshAsync());
    }

    private bool Declares(string feature) => feature switch
    {
        FeatureKeys.WorkloadProviders => ProvidersManaged,
        FeatureKeys.WorkloadOrchestrator => OrchestratorManaged,
        _ => false,
    };

    private string? NotServedReason(string feature, Basis basis)
    {
        var (fromSnapshot, state) = SourceOf(feature, basis);
        if (!fromSnapshot) return null;
        if (state is null) return "The active snapshot is not served: the applied snapshots are not loaded yet.";
        if (!state.Features.TryGetValue(feature, out var installed) || installed.Record is not null) return null;
        return AppliedSnapshotReconciler.ReasonOf(installed) ?? "The active snapshot is not served: it cannot be read on this replica.";
    }

    private (bool FromSnapshot, AppliedSnapshotState? State) SourceOf(string feature, Basis basis)
    {
        if (basis.Known is { } known) return (known.Features.ContainsKey(feature), known);
        if (basis.View is { } served) return (Declares(feature) || served.Features.ContainsKey(feature), served);
        if (Declares(feature)) return (true, null);
        return (basis.Undeclared?.Features.ContainsKey(feature) == true, basis.Undeclared);
    }

    private WorkloadSettingsSnapshot Compose(WorkloadSettingsSnapshot stored, Basis basis)
    {
        var providers = Served<DeclaredWorkloadProviders>(FeatureKeys.WorkloadProviders, basis);
        var orchestrator = Served<DeclaredWorkloadOrchestrator>(FeatureKeys.WorkloadOrchestrator, basis);
        var library = stored.Library;
        var gateway = stored.Gateway;
        if (providers is not null)
        {
            var declared = new WorkloadOrchestratorSettings { Providers = ManagedWorkloadProjection.Entries(providers) };
            library = library with
            {
                Providers = GatewayUrlsInDocument.Strip(declared).Providers,
                ConfiguredProviders = ManagedWorkloadProjection.ConfiguredProviders(providers),
            };
            gateway = GatewayUrlsInDocument.Read(declared);
        }

        if (orchestrator is not null)
        {
            var selection = ManagedWorkloadProjection.Selection(orchestrator);
            library = library with
            {
                Provider = selection.Provider,
                AllowUnpinnedImages = selection.AllowUnpinnedImages,
                Mirrors = selection.Mirrors,
            };
        }

        return new WorkloadSettingsSnapshot(library, gateway);
    }

    private TConfig? Served<TConfig>(string feature, Basis basis)
        where TConfig : class, new()
    {
        var (fromSnapshot, state) = SourceOf(feature, basis);
        if (!fromSnapshot) return null;
        if (NotServedReason(feature, basis) is { } reason)
        {
            if (unservedAsDefaults.Value) return new TConfig();
            throw new ManagedWorkloadSettingsNotServedException(feature, reason);
        }

        return state is not null && state.Features.TryGetValue(feature, out var installed) ? installed.Record as TConfig : null;
    }

    private sealed record Basis(AppliedSnapshotState? View, AppliedSnapshotState? Undeclared, AppliedSnapshotState? Known);

    private sealed class ActiveRead
    {
        private readonly Lock gate = new();
        private Task<AppliedSnapshotState>? read;

        public AppliedSnapshotState? Completed => read is { IsCompletedSuccessfully: true } done ? done.Result : null;

        public Task<AppliedSnapshotState> ReadAsync(Func<Task<AppliedSnapshotState>> start)
        {
            lock (gate)
            {
                if (read is null || read.IsFaulted || read.IsCanceled) read = start();
                return read;
            }
        }
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
