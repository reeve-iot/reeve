namespace Reeve.Infrastructure.Plugins;

public interface IPluginReloadGuard
{
    ValueTask<IAsyncDisposable> BeginAsync(Guid instanceId, CancellationToken cancellationToken);

    public static IPluginReloadGuard None { get; } = new NoPluginReloadGuard();
}

internal sealed class NoPluginReloadGuard : IPluginReloadGuard
{
    internal static readonly IAsyncDisposable Nothing = new NothingToUndo();

    public ValueTask<IAsyncDisposable> BeginAsync(Guid instanceId, CancellationToken cancellationToken)
        => ValueTask.FromResult(Nothing);

    private sealed class NothingToUndo : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
