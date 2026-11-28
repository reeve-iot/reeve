using System.Net.Http;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed class StartupSecretReferenceResolver(
    ISecretResolver resolver,
    ILogger<StartupSecretReferenceResolver> logger,
    TimeProvider timeProvider)
{
    private static readonly TimeSpan[] RetryIntervals =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)
    ];

    public async Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        IReadOnlyDictionary<string, string> references,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var deadline = timeProvider.GetUtcNow() + timeout;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (settingKey, reference) in references)
        {
            var setting = settingKey.EndsWith("_REF", StringComparison.OrdinalIgnoreCase)
                ? settingKey[..^4]
                : settingKey;
            SecretReference parsed;
            try { parsed = SecretReferenceParser.Parse(reference); }
            catch (SecretProviderException exception)
            {
                throw new InvalidOperationException($"Startup secret setting '{setting}' has an invalid reference: {exception.Message}", exception);
            }

            var attempt = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var value = await resolver.ResolveAsync(reference, cancellationToken);
                    if (string.IsNullOrWhiteSpace(value.Value))
                        throw new InvalidOperationException($"Startup secret setting '{setting}' resolved to an empty value.");
                    result[setting.Replace("__", ":", StringComparison.Ordinal)] = value.Value;
                    break;
                }
                catch (Exception exception) when (IsTransient(exception))
                {
                    var now = timeProvider.GetUtcNow();
                    var remaining = deadline - now;
                    if (remaining <= TimeSpan.Zero)
                        throw new InvalidOperationException(
                            $"Startup secret setting '{setting}' from provider '{parsed.ProviderId}' remained unavailable for {timeout.TotalSeconds:0} seconds: {FailureKind(exception)}: {exception.Message}", exception);

                    var delay = RetryIntervals[Math.Min(attempt++, RetryIntervals.Length - 1)];
                    if (delay > remaining) delay = remaining;
                    logger.LogWarning(
                        "Startup secret {Setting} from provider {ProviderId} failed ({FailureKind}): {FailureMessage}. Retrying in {RetrySeconds:0.##} seconds.",
                        setting, parsed.ProviderId, FailureKind(exception), exception.Message, delay.TotalSeconds);
                    await Task.Delay(delay, timeProvider, cancellationToken);
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException(
                        $"Startup secret setting '{setting}' from provider '{parsed.ProviderId}' failed: {FailureKind(exception)}: {exception.Message}", exception);
                }
            }
        }
        return result;
    }

    private static bool IsTransient(Exception exception)
    {
        if (exception is SecretProviderException { Kind: SecretProviderFailureKind.Unavailable } && !ContainsTlsFailure(exception))
            return true;
        return exception is HttpRequestException http && http.HttpRequestError != HttpRequestError.SecureConnectionError;
    }

    private static bool ContainsTlsFailure(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is AuthenticationException ||
                current is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
                return true;
        return false;
    }

    private static string FailureKind(Exception exception) => exception is SecretProviderException provider
        ? provider.Kind.ToString()
        : exception.GetType().Name;
}
