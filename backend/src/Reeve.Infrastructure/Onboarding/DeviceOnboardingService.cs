using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Common;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Onboarding;

public sealed class DeviceOnboardingServiceOptions
{
    public const string SectionName = "Onboarding:Service";

    public TimeSpan ProviderContextTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan ProviderCommissionTimeout { get; set; } = TimeSpan.FromMinutes(2);
}

public sealed partial class DeviceOnboardingService : IDeviceOnboardingService
{
    private readonly IPluginInstanceManager _plugins;
    private readonly IOnboardingSessionStore _store;
    private readonly IOnboardingCorrelationService _correlation;
    private readonly DeviceOnboardingServiceOptions _options;
    private readonly ILogger<DeviceOnboardingService> _logger;
    private readonly TimeProvider _time;

    private const string UnrecordableNodeReason =
        "the device joined the fabric but the onboarding session could not record it — do not retry; "
        + "remove the device from the fabric or contact an administrator before adding it again";

    public DeviceOnboardingService(
        IPluginInstanceManager pluginInstanceManager,
        IOnboardingSessionStore sessionStore,
        IOnboardingCorrelationService correlationService,
        IOptions<DeviceOnboardingServiceOptions> options,
        ILogger<DeviceOnboardingService> logger,
        TimeProvider time)
    {
        _time = time;
        _plugins = pluginInstanceManager;
        _store = sessionStore;
        _correlation = correlationService;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<DeviceOnboardingOfferDto>> GetOffersAsync(OnboardingCaller caller, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);

        var offerable = OfferableSet();
        var offers = new List<DeviceOnboardingOfferDto>();

        foreach (var instanceId in caller.AuthorizedInstanceIds)
        {
            if (ResolveOfferable(instanceId, offerable) is not { } provider)
            {
                continue;
            }

            OnboardingContext context;
            try
            {
                context = await WithTimeoutAsync(
                    t => provider.GetContextAsync(t), _options.ProviderContextTimeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Onboarding provider (instance {InstanceId}, kind {Kind}) reported unavailable: context fetch failed.",
                    instanceId, provider.OnboardingKind);

                offers.Add(new DeviceOnboardingOfferDto(
                    provider.OnboardingKind, instanceId, provider.DisplayName, new DeviceOnboardingContextDto())
                {
                    IsAvailable = false,
                    UnavailableReason = "This integration did not respond in time. It may be busy or offline.",
                });
                continue;
            }

            offers.Add(new DeviceOnboardingOfferDto(
                provider.OnboardingKind, instanceId, provider.DisplayName, MapContext(context)));
        }

        return offers;
    }

    public async Task<InitiateOnboardingResult> InitiateAsync(
        OnboardingCaller caller, InitiateDeviceOnboardingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);

        if (!caller.AuthorizedInstanceIds.Contains(request.PluginInstanceId))
        {
            return InitiateOnboardingResult.Forbidden();
        }

        if (ResolveOfferable(request.PluginInstanceId, OfferableSet()) is not { } provider)
        {
            return InitiateOnboardingResult.TargetUnavailable();
        }

        if (!KindMatches(provider, request.Kind))
        {
            return InitiateOnboardingResult.KindMismatch();
        }

        try
        {
            _ = await WithTimeoutAsync(
                t => provider.GetContextAsync(t), _options.ProviderContextTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Onboarding initiate failed for instance {InstanceId} (kind {Kind}): provider context fetch failed.",
                request.PluginInstanceId, LogValue.Safe(request.Kind));
            return InitiateOnboardingResult.TargetUnavailable();
        }

        var session = await _store
            .CreateAsync(caller.PrincipalId, request.Kind, request.PluginInstanceId, ct)
            .ConfigureAwait(false);

        return InitiateOnboardingResult.Created(MapSession(session));
    }

    public async Task<DeviceOnboardingSessionDto?> GetSessionAsync(
        string sessionId, OnboardingCaller caller, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var session = await _store.GetAsync(sessionId, caller.PrincipalId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return null;
        }

        if (session.Status == OnboardingSessionStatus.Pending)
        {
            await _store.TouchAsync(sessionId, caller.PrincipalId, ct).ConfigureAwait(false);
        }

        return MapSession(session);
    }

    public async Task<CancelOnboardingResult> CancelAsync(
        string sessionId, OnboardingCaller caller, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);

        var session = string.IsNullOrWhiteSpace(sessionId)
            ? null
            : await _store.GetAsync(sessionId, caller.PrincipalId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return CancelOnboardingResult.NotFound();
        }

        if (!caller.AuthorizedInstanceIds.Contains(session.PluginInstanceId))
        {
            return CancelOnboardingResult.Forbidden();
        }

        if (session.Status != OnboardingSessionStatus.Pending)
        {
            return CancelOnboardingResult.NotCancellable(MapSession(session));
        }

        try
        {
            await _store.CancelAsync(session.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsLostTransition(ex))
        {
            LogCancelLostRace(_logger, session.Id, session.PluginInstanceId, session.Kind);
            return CancelOnboardingResult.NotCancellable(await ReloadAsync(session, caller, ct).ConfigureAwait(false));
        }

        var persisted = await _store.GetAsync(session.Id, caller.PrincipalId, ct).ConfigureAwait(false);
        if (persisted is not null && persisted.Status != OnboardingSessionStatus.Cancelled)
        {
            _logger.LogWarning(
                "Cancel for session {SessionId} (instance {InstanceId}, kind {Kind}) left it in {Status}; reporting a refusal rather than a false success.",
                session.Id, session.PluginInstanceId, session.Kind, persisted.Status);
            return CancelOnboardingResult.NotCancellable(MapSession(persisted));
        }

        if (persisted is null)
        {
            return CancelOnboardingResult.Cancelled(
                MapSession(session) with { Status = DeviceOnboardingSessionState.Cancelled });
        }

        return CancelOnboardingResult.Cancelled(MapSession(persisted));
    }

    public async Task<CompleteOnboardingResult> CompleteAsync(
        OnboardingCaller caller, CompleteDeviceOnboardingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);

        var session = string.IsNullOrWhiteSpace(request.SessionId)
            ? null
            : await _store.GetAsync(request.SessionId, caller.PrincipalId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return CompleteOnboardingResult.NotFound();
        }

        if (!caller.AuthorizedInstanceIds.Contains(session.PluginInstanceId))
        {
            return CompleteOnboardingResult.Forbidden();
        }

        var reAttemptRetryable = session.Status == OnboardingSessionStatus.Failed
                                 && session.FailureKind == OnboardingFailureKind.Retryable;
        if (session.Status != OnboardingSessionStatus.Pending && !reAttemptRetryable)
        {
            return CompleteOnboardingResult.Ok(MapSession(session));
        }

        if (reAttemptRetryable)
        {
            var lostReopenRace = await ReopenForRetryAsync(session, caller, ct).ConfigureAwait(false);
            if (lostReopenRace is not null)
            {
                return lostReopenRace;
            }
        }

        var provider = ResolveOfferable(session.PluginInstanceId, OfferableSet());
        if (provider is null || !KindMatches(provider, session.Kind))
        {
            return await FailPendingAndReportAsync(
                session, caller, OnboardingFailureKind.Retryable, "plugin no longer available", ct).ConfigureAwait(false);
        }

        var refused = await RefuseUnusableRequestAsync(session, caller, request, ct).ConfigureAwait(false);
        if (refused is not null)
        {
            return refused;
        }

        var onboardingResult = new OnboardingResult(
            new NetworkLocation(request.NetworkLocation!.IpAddress, request.NetworkLocation.Port),
            request.Passcode,
            new DeviceDescriptor(request.DeviceDescriptor!.VendorId, request.DeviceDescriptor.ProductId, request.DeviceDescriptor.DeviceType));

        var (context, contextFailure) = await ObtainContextAsync(session, caller, provider, ct).ConfigureAwait(false);
        if (contextFailure is not null)
        {
            return contextFailure;
        }

        try
        {
            await _store.BeginCommissioningAsync(session.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsLostTransition(ex))
        {
            LogCompleteLostCommissioningRace(_logger, session.Id, session.PluginInstanceId, session.Kind);
            return CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false));
        }

        var (commission, commissionFailure) = await RunCommissionAsync(session, caller, provider, onboardingResult, context!, ct).ConfigureAwait(false);
        if (commissionFailure is not null)
        {
            return commissionFailure;
        }

        return await FinishCommissionAsync(session, caller, commission!, ct).ConfigureAwait(false);
    }

    private async Task<(OnboardingContext? Context, CompleteOnboardingResult? Failure)> ObtainContextAsync(
        OnboardingSession session, OnboardingCaller caller, IDeviceOnboardingProvider provider, CancellationToken ct)
    {
        try
        {
            return (await WithTimeoutAsync(
                t => provider.GetContextAsync(t), _options.ProviderContextTimeout, ct).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Onboarding complete failed for session {SessionId} (instance {InstanceId}, kind {Kind}): "
                + "the provider did not produce an onboarding context.",
                session.Id, session.PluginInstanceId, session.Kind);

            return (null, await FailPendingAndReportAsync(
                session, caller, OnboardingFailureKind.Retryable, "onboarding context unavailable", ct).ConfigureAwait(false));
        }
    }

    private async Task<(CommissionResult? Commission, CompleteOnboardingResult? Failure)> RunCommissionAsync(
        OnboardingSession session,
        OnboardingCaller caller,
        IDeviceOnboardingProvider provider,
        OnboardingResult onboardingResult,
        OnboardingContext context,
        CancellationToken ct)
    {
        try
        {
            return (await WithTimeoutAsync(
                t => provider.CompleteOnboardingAsync(onboardingResult, context, t),
                _options.ProviderCommissionTimeout, ct).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException ex)
            when (Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardCodes.RanNothing(ex.Code))
        {
            _logger.LogWarning(
                "Onboarding commission for session {SessionId} (instance {InstanceId}, kind {Kind}) was not run: {Code}.",
                session.Id, session.PluginInstanceId, session.Kind, ex.Code);
            await FailAsync(session, OnboardingFailureKind.Retryable, $"the plugin host did not take the commission ({ex.Code})", ct).ConfigureAwait(false);
            return (null, CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false)));
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Onboarding commission timed out for session {SessionId} (instance {InstanceId}, kind {Kind}); "
                + "leaving it commissioning — the node may already have joined, so the timeout sweep owns the verdict.",
                session.Id, session.PluginInstanceId, session.Kind);
            return (null, CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Onboarding commission threw for session {SessionId} (instance {InstanceId}, kind {Kind}); "
                + "leaving it commissioning — the node may already have joined, so the timeout sweep owns the verdict.",
                session.Id, session.PluginInstanceId, session.Kind);
            return (null, CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false)));
        }
    }

    private async Task<CompleteOnboardingResult?> RefuseUnusableRequestAsync(
        OnboardingSession session, OnboardingCaller caller, CompleteDeviceOnboardingRequest request, CancellationToken ct)
    {
        if (!NetworkLocationValidator.IsPrivateLanAddress(request.NetworkLocation?.IpAddress))
        {
            return await FailPendingAndReportAsync(
                session, caller, OnboardingFailureKind.Terminal, "invalid device address", ct).ConfigureAwait(false);
        }

        if (!NetworkLocationValidator.IsReachableFromCommissioningHost(request.NetworkLocation!.IpAddress))
        {
            return await FailPendingAndReportAsync(session, caller, OnboardingFailureKind.Terminal,
                    "the device address is only valid on the network link of whatever resolved it, so the "
                    + "commissioner cannot reach the device — add the device using its setup code instead",
                    ct)
                .ConfigureAwait(false);
        }

        if (request.DeviceDescriptor is null)
        {
            return await FailPendingAndReportAsync(
                session, caller, OnboardingFailureKind.Terminal, "invalid device descriptor", ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<CompleteOnboardingResult?> ReopenForRetryAsync(OnboardingSession session, OnboardingCaller caller, CancellationToken ct)
    {
        try
        {
            await _store.ReopenForRetryAsync(session.Id, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (IsLostTransition(ex))
        {
            LogReattemptLostReopenRace(_logger, session.Id, session.PluginInstanceId, session.Kind);
            return CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false));
        }
    }

    private async Task<CompleteOnboardingResult> FinishCommissionAsync(
        OnboardingSession session, OnboardingCaller caller, CommissionResult commission, CancellationToken ct)
    {
        if (NamesNoNode(commission.NodeId))
        {
            await FailAsync(session, OnboardingFailureKind.Retryable, "the device never joined the fabric", ct).ConfigureAwait(false);
            return CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false));
        }

        if (commission.Status != CommissionStatus.Commissioned)
        {
            _logger.LogWarning(
                "Onboarding provider reported {CommissionStatus} for session {SessionId} (instance {InstanceId}, kind {Kind}) "
                + "but named commissioned node — the node is on the fabric, so the node is recorded rather than failed.",
                commission.Status, session.Id, session.PluginInstanceId, session.Kind);
        }

        if (!await RecordCommissionedNodeAsync(session, commission.NodeId).ConfigureAwait(false))
        {
            return CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false));
        }

        try
        {
            await _correlation.CorrelateCommissionedNodeAsync(session.PluginInstanceId, commission.NodeId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Backfill correlation after recording commissioned node failed for session {SessionId} (instance {InstanceId}); the device-sync path will still correlate.",
                session.Id, session.PluginInstanceId);
        }

        return CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false));
    }

    private static bool NamesNoNode(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return true;
        }

        foreach (var c in nodeId.AsSpan().Trim())
        {
            if (c != '0')
            {
                return false;
            }
        }

        return true;
    }

    private static readonly IEqualityComparer<IDeviceOnboardingProvider> ProviderIdentity =
        EqualityComparer<IDeviceOnboardingProvider>.Create(
            (a, b) => ReferenceEquals(a, b),
            p => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(p));

    private HashSet<IDeviceOnboardingProvider> OfferableSet() =>
        new(_plugins.GetOnboardingProviders(), ProviderIdentity);

    private IDeviceOnboardingProvider? ResolveOfferable(Guid instanceId, HashSet<IDeviceOnboardingProvider> offerable)
    {
        if (PluginCapabilities.Of<IDeviceOnboardingProvider>(_plugins.GetPlugin(instanceId)) is { } provider && offerable.Contains(provider))
        {
            return provider;
        }

        return null;
    }

    private static bool IsLostTransition(Exception ex) =>
        ex is DbUpdateConcurrencyException || DatabaseContention.IsSerializationFailureOrDeadlock(ex)
        || ex is InvalidOperationException && !DatabaseContention.IsDatabaseFault(ex);

    private static bool KindMatches(IDeviceOnboardingProvider provider, string kind) =>
        string.Equals(provider.OnboardingKind, kind, StringComparison.OrdinalIgnoreCase);

    private async Task FailAsync(OnboardingSession session, OnboardingFailureKind kind, string reason, CancellationToken ct) =>
        await _store.FailAsync(session.Id, kind, reason, ct).ConfigureAwait(false);

    private async Task<CompleteOnboardingResult> FailPendingAndReportAsync(
        OnboardingSession session, OnboardingCaller caller, OnboardingFailureKind kind, string reason, CancellationToken ct)
    {
        if (!await _store.FailIfPendingAsync(session.Id, kind, reason, ct).ConfigureAwait(false))
        {
            LogCompleteMovedSessionOutOfPending(_logger, session.Id, session.PluginInstanceId, session.Kind);
        }

        return CompleteOnboardingResult.Ok(await ReloadAsync(session, caller, ct).ConfigureAwait(false));
    }

    private async Task<bool> RecordCommissionedNodeAsync(OnboardingSession session, string nodeId)
    {
        var persist = CancellationToken.None;
        try
        {
            await _store.RecordCommissionedNodeAsync(session.Id, nodeId, persist).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Session {SessionId} (instance {InstanceId}, kind {Kind}) was moved out of commissioning while node "
                + "{NodeId} was joining the fabric; the node is paired, so it is recorded over the raced verdict.",
                session.Id, session.PluginInstanceId, session.Kind, nodeId);
        }

        try
        {
            await _store.ReclaimForCommissionedNodeAsync(session.Id, nodeId, persist).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Node {NodeId} joined the fabric for session {SessionId} (instance {InstanceId}, kind {Kind}) but could "
                + "NOT be recorded on it; the node is paired with no onboarding session tracking it and needs operator attention.",
                nodeId, session.Id, session.PluginInstanceId, session.Kind);
        }

        try
        {
            await _store.EscalateRetryableFailureToTerminalAsync(session.Id, UnrecordableNodeReason, persist).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Could not mark session {SessionId} (instance {InstanceId}) non-retryable after node {NodeId} "
                + "joined the fabric unrecorded; the client may retry against already-paired hardware.",
                session.Id, session.PluginInstanceId, nodeId);
        }

        return false;
    }

    private async Task<DeviceOnboardingSessionDto> ReloadAsync(OnboardingSession session, OnboardingCaller caller, CancellationToken ct)
    {
        var reloaded = await _store.GetAsync(session.Id, caller.PrincipalId, ct).ConfigureAwait(false);
        return MapSession(reloaded ?? session);
    }

    private static DeviceOnboardingContextDto MapContext(OnboardingContext context) =>
        new(context.Thread is { } thread ? new DeviceOnboardingThreadDatasetDto(thread.OperationalDatasetTlv, thread.BorderAgentId) : null);

    private static DeviceOnboardingSessionDto MapSession(OnboardingSession s) => new(
        s.Id,
        s.Kind,
        s.PluginInstanceId,
        s.Status switch
        {
            OnboardingSessionStatus.Pending => DeviceOnboardingSessionState.Pending,
            OnboardingSessionStatus.Commissioning => DeviceOnboardingSessionState.Commissioning,
            OnboardingSessionStatus.Succeeded => DeviceOnboardingSessionState.Succeeded,
            OnboardingSessionStatus.Failed => DeviceOnboardingSessionState.Failed,
            OnboardingSessionStatus.Cancelled => DeviceOnboardingSessionState.Cancelled,
            _ => DeviceOnboardingSessionState.Pending,
        },
        s.NodeId,
        s.FailureKind switch
        {
            OnboardingFailureKind.Retryable => DeviceOnboardingFailureReasonKind.Retryable,
            OnboardingFailureKind.Terminal => DeviceOnboardingFailureReasonKind.Terminal,
            _ => DeviceOnboardingFailureReasonKind.None,
        },
        s.FailureReason,
        s.DeviceRef);

    private async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> op, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = op(linked.Token);
        var completed = await Task.WhenAny(task, Task.Delay(timeout, _time, CancellationToken.None)).ConfigureAwait(false);
        if (completed != task)
        {
            await linked.CancelAsync().ConfigureAwait(false);
            throw new TimeoutException("The onboarding provider did not respond within the allotted time.");
        }

        return await task.ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cancel lost the race for session {SessionId} (instance {InstanceId}, kind {Kind}); returning current state.")]
    private static partial void LogCancelLostRace(ILogger logger, string sessionId, Guid instanceId, string kind);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Concurrent re-attempt lost the reopen race for session {SessionId} (instance {InstanceId}, kind {Kind}); returning current state.")]
    private static partial void LogReattemptLostReopenRace(ILogger logger, string sessionId, Guid instanceId, string kind);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Concurrent complete lost the commissioning race for session {SessionId} (instance {InstanceId}, kind {Kind}); returning current state.")]
    private static partial void LogCompleteLostCommissioningRace(ILogger logger, string sessionId, Guid instanceId, string kind);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Concurrent complete moved session {SessionId} (instance {InstanceId}, kind {Kind}) out of pending before this attempt's verdict landed; returning current state instead of failing it.")]
    private static partial void LogCompleteMovedSessionOutOfPending(ILogger logger, string sessionId, Guid instanceId, string kind);
}
