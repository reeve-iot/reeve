using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginTypeView(
    IPluginInstallationRecords installations,
    IServiceScopeFactory scopes,
    PluginDevelopmentDirectory development,
    NativePluginCatalogue catalogue,
    PooledPluginFactories factories,
    PluginRegistry registry,
    PooledPartsRegistrar parts,
    IPooledTypeVerification verification,
    IPooledTypeRelease release,
    NativeBlockRetirements retirements,
    IAlertSubscriberWithdrawal alertSubscribers,
    PluginRuntimeRecords records,
    PluginTypeApplyGate gate,
    ILogger<PluginTypeView> logger) : IPluginTypeView
{
    private readonly Dictionary<string, PluginTypeStamp?> applied = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool unfinished;

    public bool Unfinished => unfinished;

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        using var exclusive = await gate.EnterAsync(cancellationToken).ConfigureAwait(false);
        var sources = await ReadAsync(cancellationToken).ConfigureAwait(false);
        foreach (var pluginTypeId in applied.Keys.Where(known => !sources.ContainsKey(known)).ToList())
        {
            await AttemptAsync(pluginTypeId, async () =>
            {
                await WithdrawAsync(pluginTypeId).ConfigureAwait(false);
                applied.Remove(pluginTypeId);
                LogWithdrawn(logger, pluginTypeId);
            }, cancellationToken).ConfigureAwait(false);
        }

        foreach (var (pluginTypeId, source) in sources.Where(pair => applied.GetValueOrDefault(pair.Key) != pair.Value.Stamp))
        {
            await AttemptAsync(pluginTypeId, async () =>
            {
                await ApplyAsync(source.Judge(), cancellationToken).ConfigureAwait(false);
                applied[pluginTypeId] = source.Stamp;
            }, cancellationToken).ConfigureAwait(false);
        }

        unfinished = applied.ContainsValue(null);
    }

    private async Task<Dictionary<string, PluginTypeSource>> ReadAsync(CancellationToken cancellationToken)
    {
        var rows = await installations.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var sources = new Dictionary<string, PluginTypeSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var ofType in rows.GroupBy(installation => installation.PluginTypeId, StringComparer.OrdinalIgnoreCase))
        {
            if (PluginInstallationPrecedence.Pick(ofType, ofType.Key) is { } picked)
            {
                sources[ofType.Key] = new PluginTypeSource(
                    new PluginTypeStamp(picked.InstalledVersion, picked.ArtifactManifestJson)
                    {
                        RepositoryId = picked.RepositoryId,
                        ArtifactSha256 = picked.ArtifactSha256,
                        SignatureStatus = picked.SignatureStatus,
                    },
                    () => catalogue.Judge(picked));
            }
        }

        foreach (var build in development.Read())
        {
            sources[build.Manifest.PluginTypeId] = new PluginTypeSource(
                new PluginTypeStamp(build.Manifest.Version, build.Manifest.RawManifestJson) { Directory = build.Manifest.DirectoryPath, BuiltUtc = build.BuiltUtc },
                () => catalogue.JudgeDevelopment(build.Manifest));
        }

        return sources;
    }

    private async Task AttemptAsync(string pluginTypeId, Func<Task> step, CancellationToken cancellationToken)
    {
        applied[pluginTypeId] = null;
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "The plugin type '{PluginTypeId}' could not be applied on this replica; the next refresh tries again.", pluginTypeId);
        }
    }

    private async Task ApplyAsync(NativeEntryReading reading, CancellationToken cancellationToken)
    {
        switch (reading)
        {
            case NativeEntryReading.Found { Entry: var entry }:
                await RegisterAsync(entry, cancellationToken).ConfigureAwait(false);
                break;
            case NativeEntryReading.Refused { Refusal: var refusal }:
                await WithdrawAsync(refusal.PluginTypeId).ConfigureAwait(false);
                registry.Refuse(refusal);
                records.RecordOccurrence(
                    refusal.PluginTypeId, new FaultSubject.Registration(refusal.PluginTypeId), refusal.Version,
                    NativePluginRefusals.Occurrence(refusal.Code, refusal.Problem));
                logger.LogWarning("The plugin type '{PluginTypeId}' {Version} is not loaded: {Problem}", refusal.PluginTypeId, refusal.Version, refusal.Problem);
                break;
        }
    }

    private async Task RegisterAsync(NativePluginEntry entry, CancellationToken cancellationToken)
    {
        WarnAbout(entry);
        retirements.End(entry.PluginTypeId);
        verification.Forget(entry.PluginTypeId);
        if (entry.Declared.Factory is { } descriptor)
        {
            var factory = factories.Create(entry);
            await PluginSensitiveConfigMigrationPass.RunFactoryBestEffortAsync(factory, scopes, logger, cancellationToken).ConfigureAwait(false);
            registry.Register(factory, entry.Version, DiscoveryMatcher.From(entry.PluginTypeId, descriptor.DiscoveryMatchers));
            registry.ClearInstanceless(entry.PluginTypeId);
        }
        else
        {
            registry.Unregister(entry.PluginTypeId);
            registry.MarkInstanceless(entry.PluginTypeId, entry.Version);
        }

        await parts.RegisterAsync(
            new PooledPartsOwner(entry.PluginTypeId, entry.Build, entry.Version, entry.RequestedFallback, entry.Declared),
            cancellationToken).ConfigureAwait(false);
        LogRegistered(logger, entry.PluginTypeId, entry.Version, entry.Build.GetType().Name);
    }

    private async Task WithdrawAsync(string pluginTypeId)
    {
        registry.Unregister(pluginTypeId);
        registry.ClearInstanceless(pluginTypeId);
        release.Release(pluginTypeId);
        _ = retirements.Begin(pluginTypeId);
        records.ForgetPartSwaps(pluginTypeId);
        await alertSubscribers.WithdrawOwnedAsync(pluginTypeId).ConfigureAwait(false);
    }

    private void WarnAbout(NativePluginEntry entry)
    {
        if (entry.UnmetFloor is { } floor)
        {
            logger.LogWarning(
                "The plugin type '{PluginTypeId}' {Version} is loaded although it asks for SDK {Floor} or later, which this host does not provide (compatibility is set to warn).",
                entry.PluginTypeId, entry.Version, floor);
        }

        if (entry.DeploymentErrors.Count > 0)
        {
            logger.LogError(
                "The plugin type '{PluginTypeId}' {Version} declares a deployment that this build refuses. It is loaded without workloads until the plugin is published again against the current manifest schema: {Errors}",
                entry.PluginTypeId, entry.Version, string.Join(" | ", entry.DeploymentErrors));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The plugin type '{PluginTypeId}' {Version} is registered on this replica ({Source}).")]
    private static partial void LogRegistered(ILogger logger, string pluginTypeId, string? version, string source);

    [LoggerMessage(Level = LogLevel.Information, Message = "The plugin type '{PluginTypeId}' is withdrawn on this replica because it is not installed any more.")]
    private static partial void LogWithdrawn(ILogger logger, string pluginTypeId);
}

internal sealed record PluginTypeStamp(string? Version, string? ManifestJson)
{
    public Guid? RepositoryId { get; init; }

    public string? ArtifactSha256 { get; init; }

    public SignatureStatus SignatureStatus { get; init; }

    public string? Directory { get; init; }

    public DateTime? BuiltUtc { get; init; }
}

internal sealed record PluginTypeSource(PluginTypeStamp Stamp, Func<NativeEntryReading> Judge);
