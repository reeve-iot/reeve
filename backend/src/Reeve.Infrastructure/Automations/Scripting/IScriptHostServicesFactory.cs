using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Scripting;

public interface IScriptHostServicesFactory
{
    IScriptHostServices Create(Guid ownerUserId, Guid executionId, ILogger logger, CancellationToken cancellationToken,
        Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder? httpCallRecorder = null);
}

internal sealed class ScriptHostServicesFactory(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory) : IScriptHostServicesFactory
{
    public IScriptHostServices Create(Guid ownerUserId, Guid executionId, ILogger logger, CancellationToken cancellationToken,
        Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder? httpCallRecorder = null) =>
        new ScriptHostServices(ownerUserId, executionId, logger, cancellationToken, scopeFactory, httpClientFactory, httpCallRecorder);
}
