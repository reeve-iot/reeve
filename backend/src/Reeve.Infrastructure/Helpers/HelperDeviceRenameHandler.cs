using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Helpers;

public sealed partial class HelperDeviceRenameHandler : IHelperDeviceRenameHandler
{
    private readonly IClusterScopeAccessor _scopes;
    private readonly HelperGraphView _view;
    private readonly IHelperEvaluationQueue _queue;
    private readonly ISystemClock _clock;
    private readonly ILogger<HelperDeviceRenameHandler> _logger;

    public HelperDeviceRenameHandler(
        IClusterScopeAccessor scopes,
        HelperGraphView view,
        IHelperEvaluationQueue queue,
        ISystemClock clock,
        ILogger<HelperDeviceRenameHandler> logger)
    {
        _scopes = scopes;
        _view = view;
        _queue = queue;
        _clock = clock;
        _logger = logger;
    }

    public void OnDeviceRenamed(string? oldFriendlyName, string? newFriendlyName)
    {
        if (string.IsNullOrWhiteSpace(oldFriendlyName) ||
            string.Equals(oldFriendlyName, newFriendlyName, StringComparison.Ordinal))
        {
            return;
        }

        using var scope = _scopes.BeginUnitOfWork();
        if (_view.TryGet() is not { } graph)
            return;
        var dependents = graph.DependentsOfDeviceName(oldFriendlyName);
        if (dependents.Count == 0)
            return;

        var now = _clock.UtcNow;
        foreach (var helperId in dependents)
        {
            _queue.Enqueue(new HelperEvaluationRequest(helperId, HelperTriggerSource.Device, now));
        }

        LogDeviceRenamed(_logger, oldFriendlyName, newFriendlyName, dependents.Count);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Device renamed from '{OldName}' to '{NewName}'; re-evaluating {Count} helper(s) that referenced the old name so their broken references become visible.")]
    private static partial void LogDeviceRenamed(ILogger logger, string oldName, string? newName, int count);
}
