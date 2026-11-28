using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Onboarding;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Onboarding;

public sealed class OnboardingCorrelationService : IOnboardingCorrelationService
{
    private readonly IOnboardingSessionStore _store;
    private readonly ReeveDbContext _db;
    private readonly ILogger<OnboardingCorrelationService> _logger;

    public OnboardingCorrelationService(
        IOnboardingSessionStore store,
        ReeveDbContext db,
        ILogger<OnboardingCorrelationService> logger)
    {
        _store = store;
        _db = db;
        _logger = logger;
    }

    public async Task CorrelateDeviceAsync(
        Guid pluginInstanceId,
        string deviceExternalId,
        string deviceRef,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceExternalId) || string.IsNullOrWhiteSpace(deviceRef))
        {
            return;
        }

        var session = await _store
            .FindCommissionedForDeviceAsync(pluginInstanceId, deviceExternalId, cancellationToken)
            .ConfigureAwait(false);
        if (session is null)
        {
            _logger.LogTrace(
                "No in-flight onboarding session correlates to device {DeviceExternalId} on plugin instance {PluginInstanceId}.",
                deviceExternalId, pluginInstanceId);
            return;
        }

        try
        {
            await _store.SucceedAsync(session.Id, deviceRef, cancellationToken).ConfigureAwait(false);

            var persisted = await _store.GetForSystemAsync(session.Id, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Onboarding session {SessionId} correlated commissioned node {NodeId} to device {DeviceRef}; session is now {Status}.",
                session.Id, session.NodeId, deviceRef, persisted?.Status);
        }
        catch (InvalidOperationException ex) when (!DatabaseContention.IsDatabaseFault(ex))
        {
            _logger.LogDebug("Onboarding session {SessionId} already resolved concurrently; skipping correlation.", session.Id);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || DatabaseContention.IsSerializationFailureOrDeadlock(ex))
        {
            _logger.LogDebug("Onboarding session {SessionId} already resolved concurrently; skipping correlation.", session.Id);
        }
    }

    public async Task CorrelateCommissionedNodeAsync(
        Guid pluginInstanceId,
        string nodeId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return;
        }

        var node = nodeId.Trim();

        var candidates = await _db.Set<DeviceSource>()
            .AsNoTracking()
            .Where(s => s.PluginInstanceId == pluginInstanceId && EF.Property<Guid?>(s, "LogicalDeviceId") != null)
            .Select(s => new { s.ExternalId, LogicalDeviceId = EF.Property<Guid?>(s, "LogicalDeviceId") })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var match = candidates.FirstOrDefault(s =>
            s.LogicalDeviceId.HasValue && NodeIdBoundary.Matches(s.ExternalId, node));
        if (match is null)
        {
            _logger.LogTrace(
                "No device yet for commissioned node {NodeId} on plugin instance {PluginInstanceId}; the forward device-sync path will correlate it.",
                node, pluginInstanceId);
            return;
        }

        await CorrelateDeviceAsync(
                pluginInstanceId, match.ExternalId, match.LogicalDeviceId!.Value.ToString(), cancellationToken)
            .ConfigureAwait(false);
    }
}
