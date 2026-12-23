using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Reeve.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Egress;

internal sealed partial class PoolTlsTrust : IHostTlsTrust, IDisposable
{
    public const int MaxRootsPemLength = 1024 * 1024;

    public static readonly TimeSpan RootsDeadline = TimeSpan.FromSeconds(5);

    private readonly Guid instanceId;
    private readonly HostCalls calls;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private X509Certificate2Collection? roots;
    private TaskCompletionSource<X509Certificate2Collection?>? fetching;
    private bool disposed;

    public PoolTlsTrust(Guid instanceId, HostCalls calls, ILogger logger)
    {
        this.instanceId = instanceId;
        this.calls = calls;
        this.logger = logger;
        ValidationCallback = (_, certificate, chain, errors) =>
        {
            if (certificate is X509Certificate2 certificate2)
            {
                return IsTrusted(certificate2, chain, errors);
            }

            using var owned = certificate is null ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return IsTrusted(owned, chain, errors);
        };
    }

    public RemoteCertificateValidationCallback ValidationCallback { get; }

    public bool IsTrusted(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0)
        {
            return false;
        }

        var listed = Roots();
        return listed is not null && ListedRootTrust.IsTrusted(listed, certificate, chain, errors);
    }

    internal async Task<string> RootsPemAsync(CancellationToken cancellationToken)
    {
        var answer = await calls.CallAsync(
            EgressTargets.TlsRoots,
            new InstanceRef(instanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolEgressJson.Default.TlsRootsResponse,
            cancellationToken,
            RootsDeadline).ConfigureAwait(false);
        return answer.CertificatesPem.Length <= MaxRootsPemLength
            ? answer.CertificatesPem
            : throw new InvalidOperationException($"The operator's trusted CA list is larger than {MaxRootsPemLength} characters and is refused.");
    }

    public void Dispose()
    {
        X509Certificate2Collection? kept;
        lock (gate)
        {
            disposed = true;
            kept = roots;
            roots = null;
        }

        Release(kept);
    }

    private X509Certificate2Collection? Roots()
    {
        TaskCompletionSource<X509Certificate2Collection?>? mine = null;
        Task<X509Certificate2Collection?> waiting;
        lock (gate)
        {
            if (roots is not null)
            {
                return roots;
            }

            if (disposed)
            {
                return null;
            }

            if (fetching is null)
            {
                mine = fetching = new TaskCompletionSource<X509Certificate2Collection?>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            waiting = fetching.Task;
        }

        if (mine is null)
        {
            return waiting.GetAwaiter().GetResult();
        }

        X509Certificate2Collection? fetched = null;
        X509Certificate2Collection? answer = null;
        try
        {
            fetched = Fetch();
        }
        finally
        {
            X509Certificate2Collection? orphan = null;
            lock (gate)
            {
                fetching = null;
                if (fetched is not null)
                {
                    if (disposed)
                    {
                        orphan = fetched;
                    }
                    else
                    {
                        roots = answer = fetched;
                    }
                }
            }

            Release(orphan);
            mine.SetResult(answer);
        }

        return answer;
    }

    private static void Release(X509Certificate2Collection? collection)
    {
        if (collection is null)
        {
            return;
        }

        foreach (var certificate in collection)
        {
            certificate.Dispose();
        }
    }

    private X509Certificate2Collection? Fetch()
    {
        try
        {
            var answer = calls.Blocking(
                EgressTargets.TlsRoots,
                new InstanceRef(instanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolEgressJson.Default.TlsRootsResponse,
                RootsDeadline);
            if (answer.CertificatesPem.Length > MaxRootsPemLength)
            {
                LogRootsTooLarge(logger, MaxRootsPemLength);
                return null;
            }

            var parsed = new X509Certificate2Collection();
            parsed.ImportFromPem(answer.CertificatesPem);
            return parsed;
        }
        catch (Exception exception)
        {
            LogRootsFailed(logger, exception.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The operator's trusted CA list could not be fetched from the backend ({Error}); certificates it would vouch for are refused until a later validation fetches it.")]
    private static partial void LogRootsFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The operator's trusted CA list is larger than {Limit} characters and is refused.")]
    private static partial void LogRootsTooLarge(ILogger logger, int limit);
}
