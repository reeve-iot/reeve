using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Repairs;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.Repairs;

public interface IPluginIssueRegistryFactory
{
    IPluginIssueRegistry Create(Guid pluginInstanceId);
}

internal sealed class PluginIssueRegistryFactory(
    IServiceScopeFactory scopeFactory,
    ISystemClock clock,
    ILoggerFactory loggerFactory,
    ISystemAlertBus alertBus) : IPluginIssueRegistryFactory
{
    public IPluginIssueRegistry Create(Guid pluginInstanceId) => new PluginIssueRegistry(
        pluginInstanceId,
        scopeFactory,
        clock,
        loggerFactory.CreateLogger($"CoreIssues.{pluginInstanceId:N}.IssueRegistry"),
        alertBus);
}
