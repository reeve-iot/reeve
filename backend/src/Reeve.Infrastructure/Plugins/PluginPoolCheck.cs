using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginPoolCheck
{
    private readonly IPooledTypeVerification verification;
    private readonly IHostRuntimeVersion hostRuntime;
    private readonly ILogger<PluginPoolCheck> logger;

    internal PluginPoolCheck(IPooledTypeVerification verification, IHostRuntimeVersion hostRuntime, ILogger<PluginPoolCheck> logger)
    {
        this.verification = verification;
        this.hostRuntime = hostRuntime;
        this.logger = logger;
    }

    internal async Task EnsureAcceptedAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (release, manifest) = (attempt.Release, attempt.Manifest);
        if (PluginBuildRef.OfManifest(
                manifest.PluginTypeId, release.Sha256, attempt.Repo.Id, release.Version, release.ManifestJson, hostRuntime) is not { } build)
        {
            return;
        }

        verification.Forget(manifest.PluginTypeId);
        try
        {
            await verification.EnsureAsync(
                attempt.PoolId,
                new PooledTypeSource(manifest.PluginTypeId, release.Version, build, build.AssemblySha256, manifest.Declared!),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException refusal) when (
            refusal.VerificationProblem is not null && PooledTypeVerification.RefusesTheBuild(refusal.Code))
        {
            throw new PluginInstallFailedException(refusal.Code, refusal.VerificationProblem!, refusal);
        }
        catch (PooledPluginCallException unfit) when (unfit.Code == PluginCallCodes.PythonUnfit)
        {
            throw new PluginInstallFailedException(PluginInstallFailedException.PoolPythonUnfitReason, unfit.Message, unfit);
        }
        catch (PluginFilesUnreadableException unreadable)
        {
            throw new PluginInstallFailedException(PluginFilesUnreadableException.Code, unreadable.Message, unreadable);
        }
        catch (Exception silence) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                silence, "The pool '{PoolId}' did not describe version {Version} of the plugin type '{PluginTypeId}'.",
                attempt.PoolId, release.Version, manifest.PluginTypeId);
            if (attempt.IsUpdate)
            {
                throw new PluginInstallFailedException(
                    PluginInstallFailedException.InstallPoolNotAnsweringReason,
                    "The plugin pool does not answer. Nothing was changed. Try again.",
                    silence);
            }
        }
    }
}
