namespace Reeve.Infrastructure.Plugins;

public interface IPluginTypeView
{
    Task RefreshAsync(CancellationToken cancellationToken);
}
