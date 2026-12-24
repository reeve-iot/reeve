using Microsoft.Extensions.Logging;
using Reeve.Application.Helpers;

namespace Reeve.Infrastructure.Helpers;

public sealed partial class HelperDeviceRenameHandler : IHelperDeviceRenameHandler
{
    private readonly HelperGraphs _graphs;
    private readonly IHelperEvaluationRequests _requests;
    private readonly ILogger<HelperDeviceRenameHandler> _logger;

    public HelperDeviceRenameHandler(
        HelperGraphs graphs,
        IHelperEvaluationRequests requests,
        ILogger<HelperDeviceRenameHandler> logger)
    {
        _graphs = graphs;
        _requests = requests;
        _logger = logger;
    }

    public void OnDeviceRenamed(string? oldFriendlyName, string? newFriendlyName)
    {
        if (string.IsNullOrWhiteSpace(oldFriendlyName) ||
            string.Equals(oldFriendlyName, newFriendlyName, StringComparison.Ordinal))
        {
            return;
        }

        if (_graphs.TryGet() is not { } graph)
            return;
        var dependents = graph.DependentsOfDeviceName(oldFriendlyName);
        if (dependents.Count == 0)
            return;

        foreach (var helperId in dependents)
        {
            _ = _requests.RequestAsync(helperId);
        }

        LogDeviceRenamed(_logger, oldFriendlyName, newFriendlyName, dependents.Count);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Device renamed from '{OldName}' to '{NewName}'; re-evaluating {Count} helper(s) that referenced the old name so their broken references become visible.")]
    private static partial void LogDeviceRenamed(ILogger logger, string oldName, string? newName, int count);
}
