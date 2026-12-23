using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.PluginHost.Loading;

internal sealed record PluginAlertSubscriber(string Name, Func<IPluginHostServices, ISystemAlertSubscriber> Create);
