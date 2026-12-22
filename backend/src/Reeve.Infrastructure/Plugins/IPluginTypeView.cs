namespace Reeve.Infrastructure.Plugins;

public interface IPluginTypeView
{
    bool Unfinished { get; }

    Task RefreshAsync(CancellationToken cancellationToken);
}
