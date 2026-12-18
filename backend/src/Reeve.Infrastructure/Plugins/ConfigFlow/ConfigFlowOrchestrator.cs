using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestrator(
    IConfigFlowStore store,
    PluginRegistry pluginRegistry,
    IInstalledPluginTypeResolver typeResolver,
    IDataProtectionProvider dataProtectionProvider,
    IAuditWriter auditWriter,
    IPluginManagementService pluginManagementService,
    IOptions<ConfigFlowOptions> options,
    ILogger<ConfigFlowOrchestrator> logger,
    IPluginHostServicesFactory hostServicesFactory,
    IPluginSystemUserResolver systemUserResolver,
    IConnectionMultiplexer connectionMultiplexer,
    ILoggerFactory loggerFactory,
    OAuthStepHandler oauthStepHandler,
    PluginOAuthClientTokenStore oauthClientTokenStore,
    OAuthReauthAlert oauthReauthAlert,
    IOptions<PluginOAuthOptions> pluginOAuthOptions,
    IInstanceConfigReader instanceConfigReader,
    ReeveDbContext dbContext,
    IPluginInstanceManager pluginInstanceManager,
    IReplicaRequestRelay replicaRelay,
    IKnownSecretRegistry knownSecrets,
    ISecretResolver secretResolver,
    Reeve.Application.Authorization.IAuthorizationService authorizationService,
    IConfigFlowEndNotifier endNotifier,
    IDeploymentCapabilities deploymentCapabilities,
    IPluginFlows flows,
    TimeProvider? timeProvider = null) : IConfigFlowOrchestrator
{
    private const string ConfigFlowEntityType = "ConfigFlow";
    private const string CrashedReason = "crashed";
    private const string PluginInstanceEntityType = "PluginInstance";

    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private int abandonedObservers;

    internal int AbandonedObservers => Volatile.Read(ref abandonedObservers);

    internal const string EncryptedPrefix = FlowAnswerProtector.EncryptedPrefix;
    internal const string JsonElementMarker = FlowAnswerProtector.JsonElementMarker;

    internal static int EffectiveSubmitTimeoutMs(ConfigFlowOptions options, string? currentStepMode)
        => string.Equals(currentStepMode, ConfigFlowStepMode.Polling.ToString(), StringComparison.Ordinal)
            ? options.PollingSubmitTimeoutMs
            : options.SubmitTimeoutMs;

    internal const string TombstoneKeyPrefix = "configflow:tombstone:";

    internal static string TombstoneKey(string flowId) => $"{TombstoneKeyPrefix}{flowId}";

    internal enum EndClaim { Won, Lost, Unavailable }
    private readonly FlowAnswerProtector answerProtector = new(dataProtectionProvider, knownSecrets, logger, "config-flow");
    private readonly IDataProtector oauthTokenProtector = dataProtectionProvider.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);
    private readonly ConfigFlowOptions opts = options.Value;

    internal static string GenerateFlowId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private async Task<IPluginHostServices> CreateHostServicesAsync(
        string flowId, Guid pendingInstanceId, string pluginTypeId, CancellationToken ct)
    {
        var flowLogger = loggerFactory.CreateLogger($"ConfigFlow.Plugin.{flowId}");
        var systemUserId = await systemUserResolver.GetSystemUserIdAsync(ct).ConfigureAwait(false);
        var (repositoryId, requested) = await ResolveRequestedAsync(pluginTypeId, ct).ConfigureAwait(false);

        return await hostServicesFactory.CreateAsync(
            new PluginHostServicesContext(
                PluginHostServicesFlow.ConfigFlow,
                InstanceId: pendingInstanceId,
                IdIsPluginInstance: false,
                RepositoryId: repositoryId,
                PluginTypeId: pluginTypeId,
                Requested: requested,
                SystemUserId: systemUserId,
                Logger: flowLogger),
            ct).ConfigureAwait(false);
    }

    private async Task<(Guid RepositoryId, PluginManifestPermissions Requested)> ResolveRequestedAsync(
        string pluginTypeId, CancellationToken ct)
    {
        var factory = pluginRegistry.Find(pluginTypeId);
        var loadedDeclaration = factory is null
            ? null
            : PluginRequestedPermissionsResolver.FromFactory(factory);
        try
        {
            return await PluginRequestedPermissionsResolver
                .ResolveAsync(dbContext, pluginTypeId, loadedDeclaration, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not resolve marketplace requested-set for '{PluginTypeId}' in config flow; using an empty grant.",
                LogValue.Safe(pluginTypeId));
            return (Reeve.Domain.Entities.PluginGrant.BundledRepositoryId, PluginManifestPermissions.Empty);
        }
    }

    private async Task<IPluginHostServices> CreateActionFlowHostServicesAsync(
        string flowId, Guid? instanceId, string pluginTypeId, CancellationToken ct)
    {
        var flowLogger = loggerFactory.CreateLogger($"ActionFlow.Plugin.{flowId}");
        var systemUserId = await systemUserResolver.GetSystemUserIdAsync(ct).ConfigureAwait(false);
        var (repositoryId, requested) = await ResolveRequestedAsync(pluginTypeId, ct).ConfigureAwait(false);

        return await hostServicesFactory.CreateAsync(
            new PluginHostServicesContext(
                PluginHostServicesFlow.Repair,
                InstanceId: instanceId ?? Guid.Empty,
                IdIsPluginInstance: instanceId.HasValue,
                RepositoryId: repositoryId,
                PluginTypeId: pluginTypeId,
                Requested: requested,
                SystemUserId: systemUserId,
                Logger: flowLogger),
            ct).ConfigureAwait(false);
    }

    public async Task<(string FlowId, ConfigFlowStep FirstStep)> StartAsync(Guid userId, string pluginTypeId, CancellationToken ct)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, CapabilityCaller.Actor, "Adding a plugin instance is refused.");
        var factory = (Reeve.Domain.Entities.PluginTypeIdForm.IsCanonical(pluginTypeId) ? await ResolveTypeAsync(pluginTypeId, ct) : null)
            ?? throw new ArgumentException($"Plugin type '{pluginTypeId}' not found.", nameof(pluginTypeId));

        var pendingInstanceId = Guid.NewGuid();
        var startAnswer = await flows.ConfigStartAsync(pluginTypeId, factory, pendingInstanceId, ct);
        if (startAnswer.Lookup != FlowLookup.Found)
        {
            throw new InvalidOperationException($"Plugin '{pluginTypeId}' does not support config flows.");
        }

        var startStep = startAnswer.Value!;

        await RefuseIfAtFlowCapAsync(userId, ct);

        var flowId = GenerateFlowId();

        var sensitiveByStep = new Dictionary<string, HashSet<string>>();
        if (FlowAnswerProtector.SecretFieldNames(startStep) is { } startSecrets)
        {
            sensitiveByStep[startStep.Id] = startSecrets;
        }

        var resolvedStartStep = await ResolveOAuth2StepAsync(startStep, flowId, userId, pluginTypeId, pendingInstanceId, ct);

        var nowUtc = DateTimeOffset.UtcNow;
        var state = new ConfigFlowState
        {
            FlowId = flowId,
            PluginTypeId = pluginTypeId,
            CurrentStepId = resolvedStartStep.Id,
            UserId = userId,
            CreatedAtUtc = nowUtc,
            Owner = replicaRelay.Local,
            StepAnswers = new Dictionary<string, Dictionary<string, object?>>(),
            AllowBack = resolvedStartStep.AllowBack,
            SensitiveFieldsByStep = sensitiveByStep,
            OwnerEntryFieldsByStep = new Dictionary<string, HashSet<string>>
            {
                [startStep.Id] = FlowAnswerProtector.OwnerEntryFieldNames(startStep),
            },
            CurrentStepMode = resolvedStartStep.Mode.ToString(),
            PendingPluginInstanceId = pendingInstanceId,
            StepHistory = new List<StepNavigationEntry>
            {
                new() { StepId = resolvedStartStep.Id, AllowBack = resolvedStartStep.AllowBack, EnteredAtUtc = nowUtc, Mode = resolvedStartStep.Mode.ToString() },
            },
        };

        await SaveNewFlowWithinCapAsync(state, ct);

        await auditWriter.WriteAsync(new AuditEntry(userId, "plugin.configflow.started", ConfigFlowEntityType, null,
            new { flowId, pluginTypeId }), ct);

        if (logger.IsEnabled(LogLevel.Information))
        {
            var loggedFlowId = LogValue.Safe(flowId);
            var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
            LogConfigFlowStarted(logger, loggedFlowId, loggedPluginTypeId, userId);
        }

        return (flowId, resolvedStartStep);
    }

    public async Task<ConfigFlowSubmitResult> SubmitAsync(
        Guid userId,
        string flowId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        CancellationToken ct)
    {
        var state = await LoadAndValidateFlowAsync(userId, flowId, ct);

        state = EnforceStepNavigation(state, stepId);

        if (IsMalformedClientValueSubmit(state, answers))
        {
            return new ConfigFlowSubmitResult.Retry("This step needs a value from the Reeve app.");
        }

        if (state.IsActionFlow)
        {
            return await SubmitActionFlowStepAsync(state, userId, flowId, stepId, answers, ct);
        }

        var factory = await ResolveTypeAsync(state.PluginTypeId, ct);
        if (factory is null)
        {
            return await EndSubmitWithoutConfigFlowAsync(state, userId, flowId, stepId, ct);
        }

        var sensitiveFieldsForStep = SensitiveFieldsForSubmit(state, stepId);

        var answersToStore = EncryptAnswers(answers, sensitiveFieldsForStep);

        if (!TryDecryptSubmitAnswers(state, answers, out var decryptedCurrentAnswers, out var decryptedPriorAnswers))
        {
            await EndFlowAsync(state, userId, ConfigFlowEndReason.Failed, ct);
            return new ConfigFlowSubmitResult.Error("A sensitive answer could not be decrypted. Please restart the flow.");
        }

        OAuthCallbackResult? oauthResult = null;
        PendingOAuthTokens? pending = null;
        var onOAuth2Step = IsOnOAuth2Step(state, stepId);
        if (onOAuth2Step)
        {
            (state, pending, var poll) = await ConsumePendingOAuthStepAsync(state, flowId, stepId, ct);
            if (poll is not null)
                return poll;
        }
        if (state.OAuthTokens is { } flowTokens)
        {
            oauthResult = TryUnprotectFlowTokens(flowTokens, flowId, stepId);
            if (oauthResult is null)
            {
                await EndFlowAsync(state, userId, ConfigFlowEndReason.Failed, ct);
                return new ConfigFlowSubmitResult.Error("OAuth token decryption failed. Please restart the flow.");
            }
        }

        try
        {
            var pendingInstanceId = PendingInstanceIdOrNew(state);
            var hostSvcs = await CreateHostServicesAsync(flowId, pendingInstanceId, state.PluginTypeId, ct);
            var context = new ConfigFlowContext
            {
                FlowId = flowId,
                UserId = userId,
                PluginTypeId = state.PluginTypeId,
                PriorStepAnswers = decryptedPriorAnswers,
                HostServices = hostSvcs,
                OAuth = onOAuth2Step ? oauthResult : null,
                PendingPluginInstanceId = state.PendingPluginInstanceId,
            };

            var submitTimeoutMs = EffectiveSubmitTimeoutMs(opts, state.CurrentStepMode);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(submitTimeoutMs), time);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var outcome = await SubmitToPluginAsync(
                factory, state, userId, stepId, flowId, decryptedCurrentAnswers, context, pendingInstanceId, hostSvcs,
                submitTimeoutMs, timeoutCts, linkedCts, ct);
            if (outcome.Early is not null)
                return outcome.Early;

            var pluginAnswer = outcome.Answer;

            if (pluginAnswer.Lookup != FlowLookup.Found)
            {
                return await EndSubmitWithoutConfigFlowAsync(state, userId, flowId, stepId, ct);
            }

            var pluginResult = pluginAnswer.Value!;

            return await ApplyPluginResultAsync(state, stepId, answersToStore, pluginResult, userId, oauthResult, ct,
                decryptedPriorAnswers, decryptedCurrentAnswers);
        }
        catch (Exception ex) when (pending is not null && ex is not ConfigFlowNotFoundException)
        {
            await oauthStepHandler.SavePendingTokensAsync(flowId, stepId, pending, CancellationToken.None);
            throw;
        }
    }

    private readonly record struct PluginSubmitOutcome(ConfigFlowSubmitResult? Early, FlowAnswer<ConfigFlowResult> Answer);

    private async Task<PluginSubmitOutcome> SubmitToPluginAsync(
        IPluginFactory factory,
        ConfigFlowState state,
        Guid userId,
        string stepId,
        string flowId,
        IReadOnlyDictionary<string, object?> decryptedCurrentAnswers,
        ConfigFlowContext context,
        Guid pendingInstanceId,
        IPluginHostServices hostSvcs,
        int submitTimeoutMs,
        CancellationTokenSource timeoutCts,
        CancellationTokenSource linkedCts,
        CancellationToken ct)
    {
        var abandoned = false;
        FlowAnswer<ConfigFlowResult> pluginAnswer;
        Task<FlowAnswer<ConfigFlowResult>>? submitTask = null;
        try
        {
            submitTask = flows.ConfigSubmitAsync(
                factory, stepId, decryptedCurrentAnswers, context, pendingInstanceId,
                TimeSpan.FromMilliseconds(submitTimeoutMs), linkedCts.Token);

            var delayTask = Task.Delay(TimeSpan.FromMilliseconds(submitTimeoutMs), time, ct);
            var winner = await Task.WhenAny(submitTask, delayTask);

            if (winner != submitTask)
            {
                abandoned = true;
                ObserveAbandonedSubmitTask(submitTask, flowId, stepId, hostSvcs);

                if (timeoutCts.IsCancellationRequested)
                {
                    return new PluginSubmitOutcome(await HandleTimeoutAsync(state, userId, stepId, flowId), default);
                }
                ct.ThrowIfCancellationRequested();
                return new PluginSubmitOutcome(await HandleTimeoutAsync(state, userId, stepId, flowId), default);
            }

            pluginAnswer = await submitTask;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return new PluginSubmitOutcome(await HandleTimeoutAsync(state, userId, stepId, flowId), default);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not FlowOwnerLostException)
        {
            if (ex is OperationCanceledException)
                throw;
            throw new OperationCanceledException(null, ex, ct);
        }
        catch (Exception ex) when (ex is not FlowOwnerLostException)
        {
            logger.LogError(ex, "Unhandled exception in SubmitAsync for flow {FlowId} step {StepId}. Type: {ExceptionType}.",
                LogValue.Safe(flowId), LogValue.Safe(stepId), ex.GetType().Name);
            var claim = await ClaimStepEndAsync(state);
            if (claim != EndClaim.Lost)
                await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, CrashedReason, state,
                    new { flowId, pluginTypeId = state.PluginTypeId, stepId, exceptionType = ex.GetType().Name }), ct);
            await EndFlowAsync(state, userId, ConfigFlowEndReason.Failed, claim, ct);
            return new PluginSubmitOutcome(new ConfigFlowSubmitResult.Error("An internal error occurred. Please try again."), default);
        }
        finally
        {
            if (!abandoned) await DisposeHostServicesAsync(hostSvcs);
        }

        return new PluginSubmitOutcome(null, pluginAnswer);
    }

    private bool TryDecryptSubmitAnswers(
        ConfigFlowState state,
        IReadOnlyDictionary<string, object?> answers,
        out IReadOnlyDictionary<string, object?> decryptedCurrentAnswers,
        out IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> decryptedPriorAnswers)
    {
        try
        {
            decryptedCurrentAnswers = AsPlainClientValue(state, DecryptAnswers(answers));
            decryptedPriorAnswers = BuildDecryptedPriorAnswers(state);
            return true;
        }
        catch (InvalidOperationException)
        {
            decryptedCurrentAnswers = null!;
            decryptedPriorAnswers = null!;
            return false;
        }
    }

    private async Task<(ConfigFlowState State, PendingOAuthTokens? Pending, ConfigFlowSubmitResult? Poll)> ConsumePendingOAuthStepAsync(
        ConfigFlowState state, string flowId, string stepId, CancellationToken ct)
    {
        var pending = await oauthStepHandler.ConsumePendingTokensAsync(flowId, stepId, ct);
        if (pending is not null)
        {
            state = state with { OAuthTokens = pending, OAuthTokensStepId = stepId };
        }
        else if (!string.Equals(state.OAuthTokensStepId, stepId, StringComparison.Ordinal))
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var loggedStepId = LogValue.Safe(stepId);
                var loggedFlowId = LogValue.Safe(flowId);
                LogOAuthStepNotYetCompleted(logger, loggedStepId, loggedFlowId);
            }
            return (state, pending, new ConfigFlowSubmitResult.Poll(stepId, 2000));
        }

        return (state, pending, null);
    }

    private OAuthCallbackResult? TryUnprotectFlowTokens(PendingOAuthTokens flowTokens, string flowId, string stepId)
    {
        try
        {
            var accessToken = oauthTokenProtector.Unprotect(flowTokens.AccessTokenEncrypted);
            var refreshToken = flowTokens.RefreshTokenEncrypted is null ? null : oauthTokenProtector.Unprotect(flowTokens.RefreshTokenEncrypted);
            knownSecrets.Register($"config-flow-oauth:{flowId:D}:access", accessToken);
            if (refreshToken is not null)
                knownSecrets.Register($"config-flow-oauth:{flowId:D}:refresh", refreshToken);
            return new OAuthCallbackResult(accessToken, refreshToken, flowTokens.ExpiresAtUtc, flowTokens.Scope);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to decrypt pending OAuth tokens for flow {FlowId} step {StepId}.", LogValue.Safe(flowId), LogValue.Safe(stepId));
            return null;
        }
    }

    private async Task<ConfigFlowSubmitResult> SubmitActionFlowStepAsync(
        ConfigFlowState state,
        Guid userId,
        string flowId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        CancellationToken ct)
    {
        var instanceId = state.ActionFlowInstanceId;
        var actionId = state.ActionId ?? string.Empty;

        var sensitiveFieldsForStep = SensitiveFieldsForSubmit(state, stepId);
        var answersToStore = EncryptAnswers(answers, sensitiveFieldsForStep);
        IReadOnlyDictionary<string, object?> decryptedCurrentAnswers;
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> decryptedPriorAnswers;
        try
        {
            decryptedCurrentAnswers = AsPlainClientValue(state, DecryptAnswers(answers));
            decryptedPriorAnswers = BuildDecryptedPriorAnswers(state);
        }
        catch (InvalidOperationException)
        {
            await EndFlowAsync(state, userId, ConfigFlowEndReason.Failed, ct);
            return new ConfigFlowSubmitResult.Error("A sensitive answer could not be decrypted. Please restart the flow.");
        }

        var hostSvcs = await CreateActionFlowHostServicesAsync(flowId, instanceId, state.PluginTypeId, ct);
        var abandoned = false;
        var context = new InstanceActionContext
        {
            FlowId = flowId,
            UserId = userId,
            PluginInstanceId = instanceId ?? Guid.Empty,
            ActionId = actionId,
            PriorStepAnswers = decryptedPriorAnswers,
            HostServices = hostSvcs,
        };

        FlowAnswer<ConfigFlowResult> pluginAnswer;
        var submitTimeoutMs = EffectiveSubmitTimeoutMs(opts, state.CurrentStepMode);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(submitTimeoutMs), time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        Task<FlowAnswer<ConfigFlowResult>>? submitTask = null;
        try
        {
            submitTask = flows.ActionSubmitAsync(
                state.PluginTypeId, stepId, decryptedCurrentAnswers, context,
                TimeSpan.FromMilliseconds(submitTimeoutMs), linkedCts.Token);

            var delayTask = Task.Delay(TimeSpan.FromMilliseconds(submitTimeoutMs), time, ct);
            var winner = await Task.WhenAny(submitTask, delayTask);

            if (winner != submitTask)
            {
                abandoned = true;
                ObserveAbandonedSubmitTask(submitTask, flowId, stepId, hostSvcs);
                if (timeoutCts.IsCancellationRequested)
                {
                    return await HandleTimeoutAsync(state, userId, stepId, flowId);
                }
                ct.ThrowIfCancellationRequested();
                return await HandleTimeoutAsync(state, userId, stepId, flowId);
            }

            pluginAnswer = await submitTask;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return await HandleTimeoutAsync(state, userId, stepId, flowId);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not FlowOwnerLostException)
        {
            if (ex is OperationCanceledException)
                throw;
            throw new OperationCanceledException(null, ex, ct);
        }
        catch (Exception ex) when (ex is not FlowOwnerLostException)
        {
            logger.LogError(ex, "Unhandled exception in action-flow SubmitAsync for flow {FlowId} step {StepId}. Type: {ExceptionType}.",
                LogValue.Safe(flowId), LogValue.Safe(stepId), ex.GetType().Name);
            var claim = await ClaimStepEndAsync(state);
            if (claim != EndClaim.Lost)
                await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, CrashedReason, state,
                    new { flowId, pluginTypeId = state.PluginTypeId, stepId, exceptionType = ex.GetType().Name }), ct);
            await EndFlowAsync(state, userId, ConfigFlowEndReason.Failed, claim, ct);
            return new ConfigFlowSubmitResult.Error("An internal error occurred. Please try again.");
        }
        finally
        {
            if (!abandoned) await DisposeHostServicesAsync(hostSvcs);
        }

        if (pluginAnswer.Lookup != FlowLookup.Found)
        {
            await CleanUpFlowAsync(state, userId, ct);
            await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, CrashedReason, state,
                new { flowId, pluginTypeId = state.PluginTypeId, stepId, reason = "action-flow-unavailable" }), ct);
            return new ConfigFlowSubmitResult.Error("The plugin action is no longer available. Please try again.");
        }

        var pluginResult = pluginAnswer.Value!;
        return await ApplyPluginResultAsync(state, stepId, answersToStore, pluginResult, userId, oauthResult: null, ct);
    }

    public async Task<FlowPlacement> GetPlacementAsync(Guid userId, string flowId, CancellationToken ct)
    {
        var state = await LoadAndValidateFlowAsync(userId, flowId, ct);
        var stepTimeout = TimeSpan.FromMilliseconds(Math.Max(opts.SubmitTimeoutMs, opts.PollingSubmitTimeoutMs));
        return new FlowPlacement(state.Owner, state.IsActionFlow ? stepTimeout : stepTimeout + typeResolver.CatchUpTimeout, flows.IsPooled(state.PluginTypeId));
    }

    public async Task<bool> TryAdoptAsync(string flowId, ReplicaProcess? from, CancellationToken ct)
    {
        if (await store.GetAsync(flowId, ct) is { IsActionFlow: false } state)
            await ResolveTypeAsync(state.PluginTypeId, ct);

        if (replicaRelay.IsStopping)
            return false;

        var local = replicaRelay.Local;
        var change = await store.ChangeOwnerAsync(flowId, from, local, ct);
        if (change == FlowOwnerChange.Changed && logger.IsEnabled(LogLevel.Information))
        {
            var loggedFlowId = LogValue.Safe(flowId);
            var previousOwner = from?.ReplicaId ?? "no recorded owner";
            LogConfigFlowAdopted(logger, loggedFlowId, local.ReplicaId, previousOwner);
        }

        return change != FlowOwnerChange.OwnedByAnother;
    }

    public async Task AbortAsync(Guid userId, string flowId, CancellationToken ct)
    {
        var state = await LoadAndValidateFlowAsync(userId, flowId, ct);
        var claim = await ClaimEndAsync(state);
        if (claim == EndClaim.Lost)
        {
            throw new ConfigFlowNotFoundException(flowId);
        }

        await ReleaseFlowAsync(state, userId, ct);
        object abortMetadata = state.IsActionFlow
            ? new { flowId, pluginTypeId = state.PluginTypeId, actionId = state.ActionId }
            : new { flowId, pluginTypeId = state.PluginTypeId };
        await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, "aborted", state, abortMetadata), ct);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var flowKind = state.IsActionFlow ? "Action flow" : "Config flow";
            var loggedFlowId = LogValue.Safe(flowId);
            LogFlowAborted(logger, flowKind, loggedFlowId, userId);
        }
        if (claim == EndClaim.Won)
        {
            endNotifier.Deliver(ConfigFlowEndTarget.From(state), ConfigFlowEndReason.Aborted, state.Owner);
        }
    }

    public async Task<(string FlowId, ConfigFlowStep FirstStep)> StartOptionsFlowAsync(Guid userId, Guid instanceId, CancellationToken ct)
    {
        var current = await pluginManagementService.GetInstanceAsync(userId, instanceId, ct);

        var factory = await ResolveTypeAsync(current.PluginTypeId, ct)
            ?? throw new ArgumentException($"Plugin type '{current.PluginTypeId}' not found.", nameof(instanceId));
        var pendingInstanceId = Guid.NewGuid();
        var startAnswer = await flows.ConfigStartAsync(current.PluginTypeId, factory, pendingInstanceId, ct);
        if (startAnswer.Lookup != FlowLookup.Found)
        {
            throw new InvalidOperationException(startAnswer.Lookup == FlowLookup.NoStartStep
                ? $"Plugin '{current.PluginTypeId}' does not declare a StartStep."
                : $"Plugin '{current.PluginTypeId}' does not support config flows.");
        }

        var startStep = startAnswer.Value!;

        await RefuseIfAtFlowCapAsync(userId, ct);

        var flowId = GenerateFlowId();

        var sensitiveByStep = new Dictionary<string, HashSet<string>>();
        if (FlowAnswerProtector.SecretFieldNames(startStep) is { } startSecrets)
        {
            sensitiveByStep[startStep.Id] = startSecrets;
        }

        var configRead = await instanceConfigReader.GetInstanceConfigForEditAsync(instanceId, ct).ConfigureAwait(false);
        var rawConfig = configRead.Config;
        var sensitiveSet = configRead.SensitiveFields(await ResolveInstanceSensitiveSetAsync(instanceId, factory, ct));
        var startSensitive = sensitiveByStep.GetValueOrDefault(startStep.Id) ?? [];
        var priorAnswers = new Dictionary<string, object?>(rawConfig.Count, StringComparer.Ordinal);
        foreach (var (k, v) in rawConfig)
        {
            priorAnswers[k] = sensitiveSet.Contains(k) || startSensitive.Contains(k)
                ? OptionsFlow.RedactedValue
                : v;
        }
        var seededStepAnswers = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal)
        {
            [OptionsFlow.PriorAnswersKey] = priorAnswers,
        };

        var resolvedStartStep = await ResolveOAuth2StepAsync(startStep, flowId, userId, current.PluginTypeId, pendingInstanceId, ct);

        var nowUtc = DateTimeOffset.UtcNow;
        var state = new ConfigFlowState
        {
            FlowId = flowId,
            PluginTypeId = current.PluginTypeId,
            CurrentStepId = resolvedStartStep.Id,
            UserId = userId,
            CreatedAtUtc = nowUtc,
            Owner = replicaRelay.Local,
            StepAnswers = seededStepAnswers,
            AllowBack = resolvedStartStep.AllowBack,
            SensitiveFieldsByStep = sensitiveByStep,
            OwnerEntryFieldsByStep = new Dictionary<string, HashSet<string>>
            {
                [startStep.Id] = FlowAnswerProtector.OwnerEntryFieldNames(startStep),
            },
            CurrentStepMode = resolvedStartStep.Mode.ToString(),
            PendingPluginInstanceId = pendingInstanceId,
            StepHistory = new List<StepNavigationEntry>
            {
                new() { StepId = resolvedStartStep.Id, AllowBack = resolvedStartStep.AllowBack, EnteredAtUtc = nowUtc, Mode = resolvedStartStep.Mode.ToString() },
            },
            IsOptionsFlow = true,
            OptionsFlowInstanceId = instanceId,
        };

        await SaveNewFlowWithinCapAsync(state, ct);

        await auditWriter.WriteAsync(new AuditEntry(userId, "pluginoptionsflow.started", PluginInstanceEntityType, instanceId,
            new { flowId, pluginTypeId = current.PluginTypeId }), ct);
        LogOptionsFlowStarted(logger, flowId, instanceId, current.PluginTypeId, userId);

        return (flowId, resolvedStartStep);
    }

    private async Task<HashSet<string>> ResolveInstanceSensitiveSetAsync(Guid instanceId, IPluginFactory factory, CancellationToken ct)
    {
        var instance = await dbContext.PluginInstances
            .AsNoTracking()
            .Where(pi => pi.Id == instanceId)
            .Select(pi => new { pi.SensitiveFieldNamesJson })
            .FirstOrDefaultAsync(ct);
        return PluginSensitiveFields.Union(factory.ConfigurationSchema, instance?.SensitiveFieldNamesJson);
    }


    public async Task<(string FlowId, ConfigFlowStep FirstStep)> StartActionFlowAsync(
        Guid userId, Guid instanceId, string actionId, CancellationToken ct)
    {
        _ = await pluginManagementService.GetInstanceAsync(userId, instanceId, ct);

        var startAnswer = await flows.ActionStartAsync(instanceId, actionId, ct);
        if (startAnswer.Lookup != FlowLookup.Found)
        {
            throw ActionFlowUnavailable(startAnswer.Lookup, instanceId, actionId);
        }

        var startStep = startAnswer.Value!;
        var pluginTypeId = pluginInstanceManager.GetPluginTypeId(instanceId)
            ?? throw new ArgumentException($"Plugin instance '{instanceId}' is not running.", nameof(instanceId));

        if (startStep.Mode == ConfigFlowStepMode.OAuth2)
        {
            throw new ArgumentException(
                $"Action flow '{actionId}' StartStep uses OAuth2 mode, which is not supported for action flows.",
                nameof(actionId));
        }

        await RefuseIfAtFlowCapAsync(userId, ct);

        var flowId = GenerateFlowId();

        var sensitiveByStep = new Dictionary<string, HashSet<string>>();
        if (FlowAnswerProtector.SecretFieldNames(startStep) is { } startSecrets)
        {
            sensitiveByStep[startStep.Id] = startSecrets;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var state = new ConfigFlowState
        {
            FlowId = flowId,
            PluginTypeId = pluginTypeId,
            CurrentStepId = startStep.Id,
            UserId = userId,
            CreatedAtUtc = nowUtc,
            Owner = replicaRelay.Local,
            StepAnswers = new Dictionary<string, Dictionary<string, object?>>(),
            AllowBack = startStep.AllowBack,
            SensitiveFieldsByStep = sensitiveByStep,
            CurrentStepMode = startStep.Mode.ToString(),
            StepHistory = new List<StepNavigationEntry>
            {
                new() { StepId = startStep.Id, AllowBack = startStep.AllowBack, EnteredAtUtc = nowUtc, Mode = startStep.Mode.ToString() },
            },
            IsActionFlow = true,
            ActionFlowInstanceId = instanceId,
            ActionId = actionId,
        };

        await SaveNewFlowWithinCapAsync(state, ct);

        await auditWriter.WriteAsync(new AuditEntry(userId, "pluginactionflow.started", PluginInstanceEntityType, instanceId,
            new { flowId, pluginTypeId, actionId }), ct);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var loggedFlowId = LogValue.Safe(flowId);
            var loggedActionId = LogValue.Safe(actionId);
            var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
            LogActionFlowStarted(logger, loggedFlowId, loggedActionId, instanceId, loggedPluginTypeId, userId);
        }

        return (flowId, startStep);
    }

    private async Task<IPluginFactory?> ResolveTypeAsync(string pluginTypeId, CancellationToken ct)
    {
        try
        {
            return await typeResolver.ResolveAsync(pluginTypeId, ct).ConfigureAwait(false);
        }
        catch (PluginTypeNotRunnableHereException)
        {
            throw new PluginTypeNotLoadedException(pluginTypeId);
        }
        catch (PluginTypeNotFoundException)
        {
            return null;
        }
    }

    private async Task RefuseIfAtFlowCapAsync(Guid userId, CancellationToken ct)
    {
        if (await store.GetUserFlowCountAsync(userId, ct) >= opts.MaxConcurrentPerUser)
        {
            throw new ConfigFlowCapExceededException(userId, opts.MaxConcurrentPerUser);
        }
    }

    private async Task SaveNewFlowWithinCapAsync(ConfigFlowState state, CancellationToken ct)
    {
        if (!await store.TryReserveUserFlowSlotAsync(state.UserId, state.FlowId, opts.MaxConcurrentPerUser, ct))
        {
            throw new ConfigFlowCapExceededException(state.UserId, opts.MaxConcurrentPerUser);
        }

        try
        {
            await store.CreateAsync(state, ct);
        }
        catch
        {
            await store.ReleaseUserFlowSlotAsync(state.UserId, state.FlowId, CancellationToken.None);
            throw;
        }
    }

    private static Exception ActionFlowUnavailable(FlowLookup lookup, Guid instanceId, string actionId) => lookup switch
    {
        FlowLookup.NotRunning => new ArgumentException($"Plugin instance '{instanceId}' is not running.", nameof(instanceId)),
        FlowLookup.NoFlows => new ArgumentException(
            $"Plugin instance '{instanceId}' does not expose instance action flows.", nameof(instanceId)),
        FlowLookup.UnknownFlow => new ArgumentException(
            $"Plugin instance '{instanceId}' has no action flow '{actionId}'.", nameof(actionId)),
        _ => new InvalidOperationException($"An action flow start was answered with the unexpected lookup {lookup}."),
    };

    private async Task<ConfigFlowSubmitResult> EndSubmitWithoutConfigFlowAsync(
        ConfigFlowState state, Guid userId, string flowId, string stepId, CancellationToken ct)
    {
        await CleanUpFlowAsync(state, userId, ct);
        await auditWriter.WriteAsync(new AuditEntry(userId, "plugin.configflow.crashed", ConfigFlowEntityType, null,
            new { flowId, pluginTypeId = state.PluginTypeId, stepId, reason = "factory-missing" }), ct);
        return new ConfigFlowSubmitResult.Error("Plugin no longer supports config flows.");
    }

    private async Task<ConfigFlowSubmitResult> HandleTimeoutAsync(
        ConfigFlowState state,
        Guid userId,
        string stepId,
        string flowId)
    {
        var ct = CancellationToken.None;
        var claim = await ClaimStepEndAsync(state);
        logger.LogWarning("Config flow {FlowId} SubmitAsync timed out after {TimeoutMs}ms for step {StepId}.",
            LogValue.Safe(flowId), opts.SubmitTimeoutMs, LogValue.Safe(stepId));
        if (claim != EndClaim.Lost)
            await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, "timeout", state,
                new
                {
                    flowId,
                    pluginTypeId = state.PluginTypeId,
                    stepId,
                    errorMessage = $"Plugin SubmitAsync timed out after {opts.SubmitTimeoutMs}ms",
                }), ct);
        await EndFlowAsync(state, userId, ConfigFlowEndReason.TimedOut, claim, ct);
        return new ConfigFlowSubmitResult.Error("The operation timed out. Please try again.");
    }

    private void ObserveAbandonedSubmitTask(
        Task submitTask, string flowId, string stepId, IPluginHostServices hostSvcs)
    {
        Interlocked.Increment(ref abandonedObservers);
        _ = submitTask
            .ContinueWith(t => LogThenReleaseAsync(t, flowId, stepId, hostSvcs), TaskScheduler.Default)
            .Unwrap()
            .ContinueWith(static r => r.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    private async Task LogThenReleaseAsync(Task t, string flowId, string stepId, IPluginHostServices hostSvcs)
    {
        try
        {
            if (t.IsFaulted)
            {
                logger.LogWarning(t.Exception?.GetBaseException(),
                    "Abandoned config-flow plugin task for flow {FlowId} step {StepId} eventually faulted. Type: {ExceptionType}.",
                    LogValue.Safe(flowId), LogValue.Safe(stepId), t.Exception?.GetBaseException().GetType().Name);
            }
            else if (t.IsCanceled)
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    var loggedFlowId = LogValue.Safe(flowId);
                    var loggedStepId = LogValue.Safe(stepId);
                    LogAbandonedTaskObservedCancellation(logger, loggedFlowId, loggedStepId);
                }
            }
            else
            {
                logger.LogWarning(
                    "Abandoned config-flow plugin task for flow {FlowId} step {StepId} eventually completed normally — plugin is non-cooperative (ignored cancellation token).",
                    LogValue.Safe(flowId), LogValue.Safe(stepId));
            }
        }
        finally
        {
            await DisposeHostServicesAsync(hostSvcs).ConfigureAwait(false);
            Interlocked.Decrement(ref abandonedObservers);
        }
    }

    private async ValueTask DisposeHostServicesAsync(IPluginHostServices hostSvcs)
    {
        try
        {
            if (hostSvcs is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (hostSvcs is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release the host services of a config-flow step.");
        }
    }

    internal const string ClientValueAnswerField = FlowAnswerProtector.ClientValueAnswerField;

    private static IReadOnlyCollection<string> SensitiveFieldsForSubmit(ConfigFlowState state, string stepId)
    {
        if (string.Equals(state.CurrentStepMode, nameof(ConfigFlowStepMode.ClientValue), StringComparison.Ordinal))
        {
            return [ClientValueAnswerField];
        }

        return state.SensitiveFieldsByStep?.TryGetValue(stepId, out var sf) == true
            ? sf
            : Array.Empty<string>();
    }

    private static IReadOnlyDictionary<string, object?> AsPlainClientValue(
        ConfigFlowState state, IReadOnlyDictionary<string, object?> answers) =>
        string.Equals(state.CurrentStepMode, nameof(ConfigFlowStepMode.ClientValue), StringComparison.Ordinal)
        && answers.TryGetValue(ClientValueAnswerField, out var value)
        && FlowAnswerValue.AsString(value) is { } text
            ? new Dictionary<string, object?>(answers, StringComparer.OrdinalIgnoreCase) { [ClientValueAnswerField] = text }
            : answers;

    private static bool IsClientValueAnswerShaped(IReadOnlyDictionary<string, object?> answers) =>
        answers.Count == 1
        && answers.TryGetValue(ClientValueAnswerField, out var value)
        && !string.IsNullOrWhiteSpace(FlowAnswerValue.AsString(value));

    internal static ConfigFlowState EnforceStepNavigation(ConfigFlowState state, string submittedStepId)
    {
        if (string.Equals(state.CurrentStepId, submittedStepId, StringComparison.Ordinal))
        {
            return state;
        }

        var history = state.StepHistory;
        if (history is null || history.Count == 0)
        {
            throw new ConfigFlowBackNotAllowedException(submittedStepId,
                $"Step '{submittedStepId}' is not the current step '{state.CurrentStepId}' and the flow has no recorded history.");
        }

        var targetIdx = history.FindIndex(e => string.Equals(e.StepId, submittedStepId, StringComparison.Ordinal));
        if (targetIdx < 0)
        {
            throw new ConfigFlowBackNotAllowedException(submittedStepId,
                $"Step '{submittedStepId}' is not part of this flow's history.");
        }

        var currentIdx = history.FindIndex(e => string.Equals(e.StepId, state.CurrentStepId, StringComparison.Ordinal));
        if (currentIdx < 0 || targetIdx >= currentIdx)
        {
            throw new ConfigFlowBackNotAllowedException(submittedStepId,
                $"Step '{submittedStepId}' is not a valid back-navigation target from '{state.CurrentStepId}'.");
        }

        var leaving = history[currentIdx];
        if (!leaving.AllowBack)
        {
            throw new ConfigFlowBackNotAllowedException(submittedStepId,
                $"Back navigation away from step '{state.CurrentStepId}' is not permitted (AllowBack=false).");
        }

        var rewoundHistory = history.Take(targetIdx + 1).ToList();
        var keptStepIds = new HashSet<string>(rewoundHistory.Select(e => e.StepId), StringComparer.Ordinal);
        var keepsOAuthTokens = state.OAuthTokensStepId is { } tokenStepId && keptStepIds.Contains(tokenStepId);

        var rewoundAnswers = RewindAnswers(state, keptStepIds, submittedStepId);

        var rewoundSensitive = state.SensitiveFieldsByStep is null
            ? null
            : new Dictionary<string, HashSet<string>>(
                state.SensitiveFieldsByStep.Where(kvp => keptStepIds.Contains(kvp.Key)),
                state.SensitiveFieldsByStep.Comparer);

        var rewoundEntry = state.OwnerEntryFieldsByStep is null
            ? null
            : new Dictionary<string, HashSet<string>>(
                state.OwnerEntryFieldsByStep.Where(kvp => keptStepIds.Contains(kvp.Key)),
                state.OwnerEntryFieldsByStep.Comparer);

        return state with
        {
            CurrentStepId = submittedStepId,
            AllowBack = rewoundHistory[^1].AllowBack,
            StepAnswers = rewoundAnswers,
            SensitiveFieldsByStep = rewoundSensitive,
            OwnerEntryFieldsByStep = rewoundEntry,
            StepHistory = rewoundHistory,
            CurrentStepMode = rewoundHistory[^1].Mode ?? state.CurrentStepMode,
            OAuthTokens = keepsOAuthTokens ? state.OAuthTokens : null,
            OAuthTokensStepId = keepsOAuthTokens ? state.OAuthTokensStepId : null,
        };
    }

    private static Dictionary<string, Dictionary<string, object?>> RewindAnswers(
        ConfigFlowState state, HashSet<string> keptStepIds, string submittedStepId)
    {
        var rewoundAnswers = new Dictionary<string, Dictionary<string, object?>>(state.StepAnswers.Count);
        foreach (var (sid, answers) in state.StepAnswers)
        {
            var kept = keptStepIds.Contains(sid) && !string.Equals(sid, submittedStepId, StringComparison.Ordinal);
            var optionsFlowPrior = state.IsOptionsFlow && string.Equals(sid, OptionsFlow.PriorAnswersKey, StringComparison.Ordinal);
            if (kept || optionsFlowPrior)
            {
                rewoundAnswers[sid] = answers;
            }
        }

        return rewoundAnswers;
    }

    private static bool IsMalformedClientValueSubmit(ConfigFlowState state, IReadOnlyDictionary<string, object?> answers) =>
        string.Equals(state.CurrentStepMode, nameof(ConfigFlowStepMode.ClientValue), StringComparison.Ordinal)
            && !IsClientValueAnswerShaped(answers);

    private static bool IsOnOAuth2Step(ConfigFlowState state, string stepId) =>
        string.Equals(state.CurrentStepMode, ConfigFlowStepMode.OAuth2.ToString(), StringComparison.Ordinal)
            && string.Equals(state.CurrentStepId, stepId, StringComparison.Ordinal);

    private static Guid PendingInstanceIdOrNew(ConfigFlowState state) =>
        state.PendingPluginInstanceId is { } pid && pid != Guid.Empty
            ? pid
            : Guid.NewGuid();

    private async Task<ConfigFlowState> LoadAndValidateFlowAsync(Guid userId, string flowId, CancellationToken ct)
    {
        var state = await store.GetAsync(flowId, ct);
        if (state is null)
        {
            throw new ConfigFlowNotFoundException(flowId);
        }
        if (state.UserId != userId)
        {
            throw new ConfigFlowAccessDeniedException(flowId);
        }

        if (await connectionMultiplexer.GetDatabase().KeyExistsAsync(TombstoneKey(flowId)))
        {
            throw new ConfigFlowNotFoundException(flowId);
        }

        return state;
    }

    private async Task<EndClaim> ClaimEndAsync(ConfigFlowState state)
    {
        try
        {
            return await TryClaimEndAsync(state) ? EndClaim.Won : EndClaim.Lost;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to claim the end of flow {FlowId}. The plugin is not told.", state.FlowId);
            return EndClaim.Unavailable;
        }
    }

    private async Task<EndClaim> ClaimStepEndAsync(ConfigFlowState state)
    {
        try
        {
            return await store.ClaimEndAsOwnerAsync(
                state.FlowId, replicaRelay.Local, TombstoneKey(state.FlowId), replicaRelay.Local?.ReplicaId ?? "local",
                opts.EndClaimTtl(), CancellationToken.None)
                ? EndClaim.Won
                : EndClaim.Lost;
        }
        catch (Exception ex) when (ex is not FlowOwnerLostException)
        {
            logger.LogWarning(ex, "Failed to claim the end of flow {FlowId}. The plugin is not told.", state.FlowId);
            return EndClaim.Unavailable;
        }
    }

    private async Task<bool> TryClaimEndAsync(ConfigFlowState state)
    {
        var db = connectionMultiplexer.GetDatabase();
        return await db.StringSetAsync(
            TombstoneKey(state.FlowId), replicaRelay.Local?.ReplicaId ?? "local", opts.EndClaimTtl(), false, When.NotExists, CommandFlags.None);
    }

    private async Task ReleaseFlowAsync(ConfigFlowState state, Guid userId, CancellationToken ct)
    {
        try
        {
            await store.DeleteAsync(state.FlowId, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete config flow {FlowId} during cleanup.", state.FlowId);
        }
        finally
        {
            await store.ReleaseUserFlowSlotAsync(userId, state.FlowId, CancellationToken.None);
        }
    }

    private async Task CleanUpFlowAsync(ConfigFlowState state, Guid userId, CancellationToken ct)
    {
        await ClaimEndAsync(state);
        await ReleaseFlowAsync(state, userId, ct);
    }

    private async Task<EndClaim> EndFlowAsync(
        ConfigFlowState state, Guid userId, ConfigFlowEndReason reason, CancellationToken ct, ReplicaProcess? owner = null) =>
        await EndFlowAsync(state, userId, reason, await ClaimEndAsync(state), ct, owner);

    private async Task<EndClaim> EndFlowAsync(
        ConfigFlowState state, Guid userId, ConfigFlowEndReason reason, EndClaim claim, CancellationToken ct, ReplicaProcess? owner = null)
    {
        await ReleaseFlowAsync(state, userId, ct);
        if (claim == EndClaim.Won)
        {
            endNotifier.Deliver(ConfigFlowEndTarget.From(state), reason, owner);
        }

        return claim;
    }

    private async Task ClaimPluginEndAsync(ConfigFlowState state)
    {
        if (await ClaimStepEndAsync(state) == EndClaim.Lost)
        {
            throw new ConfigFlowNotFoundException(state.FlowId);
        }
    }

    public async Task<ConfigFlowEndTarget?> EndExpiredAsync(string flowId, DateTimeOffset now, CancellationToken ct)
    {
        var state = await store.GetAsync(flowId, ct);
        if (state is null)
        {
            await store.RemoveDeadlineAsync(flowId, ct);
            return null;
        }

        if (await store.GetDeadlineAsync(flowId, ct) is not { } deadline || deadline > now)
        {
            return null;
        }

        var won = await TryClaimEndAsync(state);
        await ReleaseFlowAsync(state, state.UserId, ct);
        if (!won)
        {
            return null;
        }

        var target = ConfigFlowEndTarget.From(state);
        endNotifier.Deliver(target, ConfigFlowEndReason.Expired, state.Owner);
        return target;
    }

    private async Task<ConfigFlowSubmitResult> ApplyPluginResultAsync(
        ConfigFlowState state,
        string stepId,
        Dictionary<string, object?> answersToStore,
        ConfigFlowResult result,
        Guid userId,
        OAuthCallbackResult? oauthResult,
        CancellationToken ct,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? decryptedPriorAnswers = null,
        IReadOnlyDictionary<string, object?>? decryptedCurrentAnswers = null)
    {
        switch (result)
        {
            case ConfigFlowResult.NextStep next:
                return await ApplyNextStepAsync(state, stepId, answersToStore, next, userId, decryptedPriorAnswers, decryptedCurrentAnswers, ct);

            case ConfigFlowResult.Finish finish:
                return await ApplyFinishAsync(state, stepId, finish, userId, oauthResult, decryptedPriorAnswers, decryptedCurrentAnswers, ct);

            case ConfigFlowResult.Retry retry:
            {
                await store.SaveStepAsync(state, replicaRelay.Local, ct);
                return new ConfigFlowSubmitResult.Retry(retry.Message);
            }

            case ConfigFlowResult.Error error:
            {
                await ClaimPluginEndAsync(state);
                await ReleaseFlowAsync(state, userId, ct);
                await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, CrashedReason, state,
                    new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId, stepId }), ct);
                return new ConfigFlowSubmitResult.Error(error.Message);
            }

            case ConfigFlowResult.Poll poll:
            {
                await store.SaveStepAsync(state, replicaRelay.Local, ct);
                return new ConfigFlowSubmitResult.Poll(poll.StepId, poll.IntervalMs);
            }

            default:
                logger.LogError("Unknown ConfigFlowResult type {Type} for flow {FlowId}.", result.GetType().Name, state.FlowId);
                await EndFlowAsync(state, userId, ConfigFlowEndReason.Failed, await ClaimStepEndAsync(state), ct);
                return new ConfigFlowSubmitResult.Error("An internal error occurred.");
        }
    }

    private async Task<ConfigFlowSubmitResult> ApplyNextStepAsync(
        ConfigFlowState state,
        string stepId,
        Dictionary<string, object?> answersToStore,
        ConfigFlowResult.NextStep next,
        Guid userId,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? decryptedPriorAnswers,
        IReadOnlyDictionary<string, object?>? decryptedCurrentAnswers,
        CancellationToken ct)
    {
        var newStepAnswers = new Dictionary<string, Dictionary<string, object?>>(state.StepAnswers)
        {
            [stepId] = answersToStore,
        };
        var newSensitiveFields = new Dictionary<string, HashSet<string>>(
            state.SensitiveFieldsByStep ?? new Dictionary<string, HashSet<string>>());
        if (FlowAnswerProtector.SecretFieldNames(next.Step) is { } nextSecrets)
        {
            newSensitiveFields[next.Step.Id] = nextSecrets;
        }
        var newEntryFields = new Dictionary<string, HashSet<string>>(
            state.OwnerEntryFieldsByStep ?? new Dictionary<string, HashSet<string>>())
        {
            [next.Step.Id] = FlowAnswerProtector.OwnerEntryFieldNames(next.Step),
        };

        var oauthAnswers = (decryptedPriorAnswers?.Values.SelectMany(values => values)
            ?? Enumerable.Empty<KeyValuePair<string, object?>>())
            .Concat(decryptedCurrentAnswers ?? new Dictionary<string, object?>());
        var oauthFields = (state.SensitiveFieldsByStep ?? new Dictionary<string, HashSet<string>>())
            .Values.SelectMany(names => names).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resolvedNext = await ResolveOAuth2StepAsync(next.Step, state.FlowId, userId, state.PluginTypeId,
            state.PendingPluginInstanceId ?? Guid.Empty, ct, oauthAnswers, oauthFields);

        var newHistory = NextStepHistory(state, resolvedNext);

        var signsInAgain = resolvedNext.Mode == ConfigFlowStepMode.OAuth2
            && string.Equals(resolvedNext.Id, state.OAuthTokensStepId, StringComparison.Ordinal);
        var updated = state with
        {
            CurrentStepId = resolvedNext.Id,
            StepAnswers = newStepAnswers,
            OAuthTokens = signsInAgain ? null : state.OAuthTokens,
            OAuthTokensStepId = signsInAgain ? null : state.OAuthTokensStepId,
            AllowBack = resolvedNext.AllowBack,
            SensitiveFieldsByStep = newSensitiveFields,
            OwnerEntryFieldsByStep = newEntryFields,
            CurrentStepMode = resolvedNext.Mode.ToString(),
            StepHistory = newHistory,
        };
        await store.SaveStepAsync(updated, replicaRelay.Local, ct);
        return new ConfigFlowSubmitResult.NextStep(resolvedNext);
    }

    private static List<StepNavigationEntry> NextStepHistory(ConfigFlowState state, ConfigFlowStep resolvedNext)
    {
        var newHistory = state.StepHistory is null
            ? new List<StepNavigationEntry>()
            : new List<StepNavigationEntry>(state.StepHistory);
        var existingIdx = newHistory.FindIndex(e => string.Equals(e.StepId, resolvedNext.Id, StringComparison.Ordinal));
        if (existingIdx >= 0)
        {
            newHistory[existingIdx] = newHistory[existingIdx] with
            {
                AllowBack = resolvedNext.AllowBack,
                Mode = resolvedNext.Mode.ToString(),
            };
        }
        else
        {
            newHistory.Add(new StepNavigationEntry
            {
                StepId = resolvedNext.Id,
                AllowBack = resolvedNext.AllowBack,
                EnteredAtUtc = DateTimeOffset.UtcNow,
                Mode = resolvedNext.Mode.ToString(),
            });
        }

        return newHistory;
    }

    private async Task<ConfigFlowSubmitResult> ApplyFinishAsync(
        ConfigFlowState state,
        string stepId,
        ConfigFlowResult.Finish finish,
        Guid userId,
        OAuthCallbackResult? oauthResult,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? decryptedPriorAnswers,
        IReadOnlyDictionary<string, object?>? decryptedCurrentAnswers,
        CancellationToken ct)
    {
        await ClaimPluginEndAsync(state);

        if (state.IsActionFlow)
            return await FinishActionFlowAsync(state, finish, userId, ct);

        Guid instanceId;
        try
        {
            instanceId = await SaveFinishedInstanceAsync(state, stepId, finish, userId, oauthResult, decryptedPriorAnswers, decryptedCurrentAnswers, ct);
        }
        catch (UnconfirmedHostFieldsException unconfirmed)
        {
            await ReleaseFlowAsync(state, userId, ct);
            await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, "refused", state,
                new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId, reason = "unconfirmed-host-fields", fields = unconfirmed.Fields }), ct);
            var labels = string.Join(", ", unconfirmed.Labels.Select(label => $"'{label}'"));
            return new ConfigFlowSubmitResult.Error(
                $"Nothing was saved: the plugin filled in {labels} with an address you did not enter. " +
                $"The plugin must ask you for this address in its {labels} field.");
        }
        catch (Reeve.Application.Plugins.PluginConfigFieldInvalidException invalid)
        {
            logger.LogWarning("Config flow {FlowId} finished with an invalid value in config field(s) {Fields}.",
                state.FlowId, string.Join(", ", invalid.InvalidFields));
            await ReleaseFlowAsync(state, userId, ct);
            await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, "refused", state,
                new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId, reason = "invalid-config-fields", fields = invalid.InvalidFields }), ct);
            var labels = PluginConfigHosts.LabelsOf(invalid.InvalidFields, pluginRegistry.Find(state.PluginTypeId)?.ConfigurationSchema);
            return new ConfigFlowSubmitResult.Error(
                $"The value of {string.Join(", ", labels.Select(label => $"'{label}'"))} is not valid. Start again and correct it.");
        }
        catch (CapabilitySwitchedOffException)
        {
            await ReleaseFlowAsync(state, userId, ct);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to {Mode} PluginInstance for flow {FlowId}.",
                state.IsOptionsFlow ? "update" : "create", state.FlowId);
            await ReleaseFlowAsync(state, userId, ct);
            await auditWriter.WriteAsync(new AuditEntry(userId, "plugin.configflow.crashed", ConfigFlowEntityType, null,
                new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId, phase = state.IsOptionsFlow ? "update-instance" : "create-instance", exceptionType = ex.GetType().Name }), ct);
            return new ConfigFlowSubmitResult.Error(state.IsOptionsFlow
                ? "Failed to update the plugin instance. Please try again."
                : "Failed to create the plugin instance. Please try again.");
        }

        await ReleaseFlowAsync(state, userId, ct);
        await auditWriter.WriteAsync(new AuditEntry(userId, "plugin.configflow.finished", ConfigFlowEntityType, null,
            new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId, instanceId, optionsFlow = state.IsOptionsFlow }), ct);
        LogConfigFlowFinished(logger, state.FlowId, state.IsOptionsFlow ? "updated" : "created", instanceId);
        return new ConfigFlowSubmitResult.Done(instanceId);
    }

    private async Task<ConfigFlowSubmitResult> FinishActionFlowAsync(
        ConfigFlowState state, ConfigFlowResult.Finish finish, Guid userId, CancellationToken ct)
    {
        if (state.ActionFlowInstanceId is Guid actionInstanceId)
        {
            await ReleaseFlowAsync(state, userId, ct);
            await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, "finished", state,
                new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId, actionId = state.ActionId }), ct);
            LogActionFlowFinishedInPlace(logger, state.FlowId, state.ActionId, actionInstanceId);

            return new ConfigFlowSubmitResult.Done(actionInstanceId, finish.FinalConfig);
        }

        logger.LogError("Action flow {FlowId} ({ActionId}) reached Finish with no ActionFlowInstanceId; aborting.",
            state.FlowId, state.ActionId);
        await ReleaseFlowAsync(state, userId, ct);
        await auditWriter.WriteAsync(ConfigFlowAudit.End(userId, CrashedReason, state,
            new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId, actionId = state.ActionId, reason = "action-flow-missing-instance-id" }), ct);
        return new ConfigFlowSubmitResult.Error("The plugin action is no longer available. Please try again.");
    }

    private async Task<Guid> SaveFinishedInstanceAsync(
        ConfigFlowState state,
        string stepId,
        ConfigFlowResult.Finish finish,
        Guid userId,
        OAuthCallbackResult? oauthResult,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? decryptedPriorAnswers,
        IReadOnlyDictionary<string, object?>? decryptedCurrentAnswers,
        CancellationToken ct)
    {
        Guid instanceId;
        var finalConfig = finish.FinalConfig.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value?.ToString() ?? string.Empty);

        var pluginFactory = pluginRegistry.Find(state.PluginTypeId);
        var displayName = pluginFactory?.DisplayName ?? state.PluginTypeId;

        if (state.IsOptionsFlow && state.OptionsFlowInstanceId is Guid existingId)
        {
            var stripped = new Dictionary<string, string>(finalConfig.Count, StringComparer.Ordinal);
            foreach (var (k, v) in finalConfig)
            {
                if (string.Equals(v, OptionsFlow.RedactedValue, StringComparison.Ordinal))
                {
                    continue;
                }
                stripped[k] = v;
            }
            var existingConfig = (await instanceConfigReader.GetInstanceConfigForEditAsync(existingId, ct).ConfigureAwait(false)).Config;
            var merged = new Dictionary<string, string>(existingConfig, StringComparer.Ordinal);
            foreach (var (k, v) in stripped) merged[k] = v;
            await RefuseUnconfirmedHostFieldsAsync(state, stepId, merged, existingConfig, decryptedPriorAnswers, decryptedCurrentAnswers, ct);

            var current = await pluginManagementService.GetInstanceAsync(userId, existingId, ct);
            var updateRequest = new UpdatePluginInstanceRequest(current.DisplayName, current.IsEnabled, merged);
            var updated = await pluginManagementService.UpdateInstanceAsync(
                userId, existingId, updateRequest, ct, ComputeFinishSensitiveFieldNames(state, merged));
            instanceId = updated.Id;

            await auditWriter.WriteAsync(new AuditEntry(userId, "pluginoptionsflow.finished", PluginInstanceEntityType, instanceId,
                new { flowId = state.FlowId, pluginTypeId = state.PluginTypeId }), ct);
        }
        else
        {
            await RefuseUnconfirmedHostFieldsAsync(state, stepId, finalConfig, null, decryptedPriorAnswers, decryptedCurrentAnswers, ct);
            var request = new CreatePluginInstanceRequest(
                state.PluginTypeId,
                $"{displayName} Instance",
                true,
                finalConfig);

            var sensitiveFieldNames = ComputeFinishSensitiveFieldNames(state, finalConfig);

            var created = await pluginManagementService.CreateInstanceAsync(userId, request, ct, sensitiveFieldNames);
            instanceId = created.Id;
        }

        if (oauthResult is not null)
        {
            await oauthClientTokenStore.SaveAsync(
                instanceId,
                new OAuthClientTokenSet(oauthResult.AccessToken, oauthResult.RefreshToken, oauthResult.ExpiresAtUtc, oauthResult.Scope),
                ct);
            await auditWriter.WriteAsync(new AuditEntry(userId, "plugin.oauth.token_persisted", PluginInstanceEntityType, instanceId,
                new { flowId = state.FlowId, scope = oauthResult.Scope }), ct);
            if (state.IsOptionsFlow)
                await oauthReauthAlert.ReauthorisedAsync(instanceId, userId, ct);
        }

        return instanceId;
    }

    private Dictionary<string, IReadOnlyDictionary<string, object?>> BuildDecryptedPriorAnswers(ConfigFlowState state)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, object?>>(state.StepAnswers.Count);
        foreach (var (sid, stepAnswers) in state.StepAnswers)
        {
            result[sid] = DecryptAnswers(stepAnswers, state.PendingPluginInstanceId, state.FlowId);
        }
        return result;
    }

    internal IReadOnlyDictionary<string, object?> DecryptAnswers(
        IReadOnlyDictionary<string, object?> answers, Guid? instanceId = null, string? flowId = null) =>
        answerProtector.DecryptAnswers(answers, instanceId, flowId);

    private async Task<ConfigFlowStep> ResolveOAuth2StepAsync(
        ConfigFlowStep step,
        string flowId,
        Guid userId,
        string pluginTypeId,
        Guid pendingPluginInstanceId,
        CancellationToken ct,
        IEnumerable<KeyValuePair<string, object?>>? answers = null,
        IReadOnlySet<string>? declaredSecretFields = null)
    {
        if (step.Mode != ConfigFlowStepMode.OAuth2)
        {
            return step;
        }
        if (step.OAuth2Definition is null)
        {
            throw new InvalidOperationException(
                $"Plugin '{pluginTypeId}' returned an OAuth2 step '{step.Id}' without an OAuth2Definition.");
        }
        var validationError = oauthStepHandler.ValidateDefinition(step.OAuth2Definition, pluginTypeId);
        if (validationError is not null)
        {
            throw new InvalidOperationException(
                $"Plugin '{pluginTypeId}' OAuth2 definition rejected: {validationError}.");
        }

        var definition = step.OAuth2Definition;
        if (SecretReferenceParser.IsReference(definition.ClientSecret))
        {
            var secretFieldSet = SecretBearingFields.Of(pluginRegistry.Find(pluginTypeId)?.ConfigurationSchema,
                declaredSecretFields);
            var isSubmittedSecret = answers is not null
                && OAuthSecretReferencePolicy.IsSubmittedBySecretField(definition.ClientSecret, answers, secretFieldSet);
            if (!isSubmittedSecret)
                throw new InvalidOperationException("OAuth secret reference must be submitted as a secret-bearing flow answer.");
            await authorizationService.EnsurePermissionAsync(userId,
                Reeve.Domain.Permissions.PermissionCodes.SecretsBind, ct).ConfigureAwait(false);
            try
            {
                var resolved = await secretResolver.ResolveAsync(definition.ClientSecret[4..], ct).ConfigureAwait(false);
                definition = definition with { ClientSecret = resolved.Value };
            }
            catch (SecretProviderException ex)
            {
                await auditWriter.WriteAsync(new AuditEntry(userId, "secrets.resolve_failed", ConfigFlowEntityType, pendingPluginInstanceId,
                    new { reference = definition.ClientSecret, failure = ex.Kind.ToString() }), ct).ConfigureAwait(false);
                if (ex.Kind == SecretProviderFailureKind.Unavailable)
                    throw new SecretProviderException(ex.Kind, "The secret provider holding the OAuth client secret could not be reached.");
                throw SecretReferenceRefusedException.From(ex);
            }
        }
        var redirectUri = BuildRedirectUri();
        var (_, requested) = await ResolveRequestedAsync(pluginTypeId, ct).ConfigureAwait(false);
        var binding = new OAuthStateBindingInput
        {
            GrantedHosts = requested.Hosts,
            FlowId = flowId,
            StepId = step.Id,
            PluginTypeId = pluginTypeId,
            UserId = userId,
            PluginInstanceId = pendingPluginInstanceId,
            RedirectUri = redirectUri,
        };
        var url = await oauthStepHandler.BuildAuthorizationUrlAsync(definition, binding, ct);
        return step with { OAuthAuthorizationUrl = url };
    }

    private string BuildRedirectUri()
    {
        var baseUrl = pluginOAuthOptions.Value.PublicBaseUrl?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            baseUrl = "https://localhost";
        }
        return $"{baseUrl}{OAuthStepHandler.RedirectPath}";
    }

    private async Task RefuseUnconfirmedHostFieldsAsync(
        ConfigFlowState state,
        string submittedStepId,
        IReadOnlyDictionary<string, string> result,
        IReadOnlyDictionary<string, string>? stored,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? priorAnswers,
        IReadOnlyDictionary<string, object?>? currentAnswers,
        CancellationToken ct)
    {
        var factory = pluginRegistry.Find(state.PluginTypeId);
        var builtIn = factory is null ? PluginManifestPermissions.Empty : PluginRequestedPermissionsResolver.FromFactory(factory);
        var (_, requested) = await PluginRequestedPermissionsResolver
            .ResolveAsync(dbContext, state.PluginTypeId, builtIn, ct).ConfigureAwait(false);
        var fields = PluginConfigHostFields.ReadBy(builtIn.Hosts.Concat(requested.Hosts));
        if (fields.Count == 0) return;

        var entryFields = state.OwnerEntryFieldsByStep ?? new Dictionary<string, HashSet<string>>();
        IReadOnlyDictionary<string, object?> EnteredIn(string stepId, IReadOnlyDictionary<string, object?> answers) =>
            entryFields.TryGetValue(stepId, out var names)
                ? answers.Where(pair => names.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
        var ownerAnswers = (priorAnswers ?? new Dictionary<string, IReadOnlyDictionary<string, object?>>())
            .Where(step => !string.Equals(step.Key, submittedStepId, StringComparison.Ordinal))
            .Select(step => EnteredIn(step.Key, step.Value))
            .Append(EnteredIn(submittedStepId, currentAnswers ?? new Dictionary<string, object?>()));
        var unconfirmed = PluginConfigHostFields.Unconfirmed(fields, result, stored, ownerAnswers);
        if (unconfirmed.Count == 0) return;

        throw new UnconfirmedHostFieldsException(unconfirmed, PluginConfigHosts.LabelsOf(unconfirmed, factory?.ConfigurationSchema));
    }

    private sealed class UnconfirmedHostFieldsException(IReadOnlyList<string> fields, IReadOnlyList<string> labels) : Exception
    {
        public IReadOnlyList<string> Fields { get; } = fields;
        public IReadOnlyList<string> Labels { get; } = labels;
    }

    internal static IReadOnlyCollection<string> ComputeFinishSensitiveFieldNames(
        ConfigFlowState state,
        IReadOnlyDictionary<string, string> finalConfig)
    {
        if (state.SensitiveFieldsByStep is null || state.SensitiveFieldsByStep.Count == 0)
        {
            return Array.Empty<string>();
        }
        var union = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stepSet in state.SensitiveFieldsByStep.Values)
        {
            foreach (var name in stepSet)
            {
                if (finalConfig.ContainsKey(name))
                {
                    union.Add(name);
                }
            }
        }
        return union;
    }

    internal Dictionary<string, object?> EncryptAnswers(
        IReadOnlyDictionary<string, object?> answers, IReadOnlyCollection<string> sensitiveFieldNames) =>
        answerProtector.EncryptAnswers(answers, sensitiveFieldNames);

    [LoggerMessage(Level = LogLevel.Information, Message = "Config flow {FlowId} started for plugin {PluginTypeId} by user {UserId}.")]
    private static partial void LogConfigFlowStarted(ILogger logger, string flowId, string pluginTypeId, Guid userId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "OAuth2 step {StepId} for flow {FlowId} not yet completed by user; returning Poll.")]
    private static partial void LogOAuthStepNotYetCompleted(ILogger logger, string stepId, string flowId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Config flow {FlowId} adopted by {ReplicaId} from {PreviousOwner}.")]
    private static partial void LogConfigFlowAdopted(ILogger logger, string flowId, string replicaId, string previousOwner);

    [LoggerMessage(Level = LogLevel.Information, Message = "{FlowKind} {FlowId} aborted by user {UserId}.")]
    private static partial void LogFlowAborted(ILogger logger, string flowKind, string flowId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Options flow {FlowId} started for instance {InstanceId} (plugin {PluginTypeId}) by user {UserId}.")]
    private static partial void LogOptionsFlowStarted(ILogger logger, string flowId, Guid instanceId, string pluginTypeId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Action flow {FlowId} ({ActionId}) started for instance {InstanceId} (plugin {PluginTypeId}) by user {UserId}.")]
    private static partial void LogActionFlowStarted(ILogger logger, string flowId, string actionId, Guid instanceId, string pluginTypeId, Guid userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Abandoned config-flow plugin task for flow {FlowId} step {StepId} eventually observed cancellation.")]
    private static partial void LogAbandonedTaskObservedCancellation(ILogger logger, string flowId, string stepId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Action flow {FlowId} ({ActionId}) finished in place for instance {InstanceId}.")]
    private static partial void LogActionFlowFinishedInPlace(ILogger logger, string flowId, string? actionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Config flow {FlowId} finished, {Action} instance {InstanceId}.")]
    private static partial void LogConfigFlowFinished(ILogger logger, string flowId, string action, Guid instanceId);
}
