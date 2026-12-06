using Reeve.PluginAbstractions.Views;

namespace Reeve.PluginHost.Protocol.Plugins;

public sealed record MenuNavEntry(string Label, string ViewId, string? Icon);

public sealed record ActionFlowEntry(string ActionId, string Label, string? RequiredClientCapability);

public sealed record MenuFailure(string Member, string ExceptionType)
{
    public const string Views = "views";
    public const string Navigation = "navigation";
    public const string Actions = "actions";
}

public sealed record InstanceMenu(
    IReadOnlyList<PluginViewDescriptor>? Views,
    IReadOnlyList<MenuNavEntry>? Navigation,
    IReadOnlyList<ActionFlowEntry>? Actions,
    IReadOnlyList<MenuFailure> Failures);
