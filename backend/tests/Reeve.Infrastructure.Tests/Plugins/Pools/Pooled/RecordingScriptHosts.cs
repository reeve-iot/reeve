using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingScriptHosts : IScriptHostServicesFactory
{
    public ConcurrentQueue<(Guid OwnerUserId, Guid ExecutionId)> Created { get; } = new();

    public IScriptHostServices Host { get; } = Substitute.For<IScriptHostServices>();

    public IScriptHostServicesFactory? Real { get; set; }

    public IScriptHostServices Create(Guid ownerUserId, Guid executionId, ILogger logger, CancellationToken cancellationToken, IWorkflowHttpCallRecorder? httpCallRecorder = null)
    {
        Created.Enqueue((ownerUserId, executionId));
        return Real?.Create(ownerUserId, executionId, logger, cancellationToken, httpCallRecorder) ?? Host;
    }
}
