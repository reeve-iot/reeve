using Reeve.PluginAbstractions;

namespace Reeve.Plugins.RemovedHostTypeFixture;

public sealed class UsesRemovedFacade(IRemovedFacade facade)
{
    public IRemovedFacade Facade { get; } = facade;
}
