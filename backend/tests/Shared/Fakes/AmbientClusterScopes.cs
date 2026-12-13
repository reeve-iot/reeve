using System.Data.Common;
using Reeve.Cluster;

namespace Reeve.Tests.Shared;

internal sealed class AmbientClusterScopes : IClusterScopeAccessor
{
    private static readonly AsyncLocal<AmbientScope?> Ambient = new();

    public IClusterScope? Current => Ambient.Value;

    public IClusterScopeHandle BeginUnitOfWork() => Begin(ClusterScopeKind.UnitOfWork);

    public IClusterScopeHandle BeginBackground() => Begin(ClusterScopeKind.Background);

    private static AmbientScope Begin(ClusterScopeKind kind)
    {
        var scope = new AmbientScope(kind, Ambient.Value);
        Ambient.Value = scope;
        return scope;
    }

    internal sealed class AmbientScope(ClusterScopeKind kind, AmbientScope? parent) : IClusterScope, IClusterScopeHandle
    {
        public ClusterScopeKind Kind => kind;
        public IReadOnlyList<long> Seqs => [];
        public bool CommitRefused => false;
        public bool AcknowledgedAtCommit => false;
        public IGeneration? PinnedGeneration { get; set; }
        public IReadOnlyCollection<DbTransaction> OpenTransactions => [];
        public IClusterScope Scope => this;
        public void Dispose() => Ambient.Value = parent;
    }
}

internal sealed class PinningGenerations(IClusterGenerations store, AmbientClusterScopes scopes) : IClusterGenerations
{
    public IGeneration? Current => store.Current;

    public IGeneration? TryPin() => scopes.Current is AmbientClusterScopes.AmbientScope scope
        ? scope.PinnedGeneration ??= store.TryPin()
        : throw new InvalidOperationException("TryPin needs a live scope");
}

internal sealed class FakeConfigActionRunner : Reeve.Application.Generations.IConfigActionRunner
{
    private int skipped;

    public bool Serves { get; set; } = true;

    public int Skipped => Volatile.Read(ref skipped);

    public async Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        if (!Serves)
        {
            Interlocked.Increment(ref skipped);
            return false;
        }

        await action(cancellationToken);
        return true;
    }
}
