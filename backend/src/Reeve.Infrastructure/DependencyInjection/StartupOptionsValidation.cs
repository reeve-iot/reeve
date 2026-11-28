using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.DependencyInjection;

public static class StartupOptionsValidation
{
    public static async Task ValidateThenAsync(
        IServiceProvider services,
        Func<Task> schemaWork,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schemaWork);
        await ValidateAsync(services, cancellationToken).ConfigureAwait(false);
        await schemaWork().ConfigureAwait(false);
    }

    public static async Task ValidateAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
#pragma warning disable SYSLIB0066
        var syncValidator = services.GetService<IStartupValidator>();
#pragma warning restore SYSLIB0066
        var validators = services.GetServices<IAsyncStartupValidator>().ToArray();
        if (syncValidator is not null && !validators.Any(validator => ReferenceEquals(validator, syncValidator)))
        {
            throw new InvalidOperationException(
                $"{syncValidator.GetType()} is registered only as a synchronous startup validator, which makes the host skip every asynchronous one. Register it as {nameof(IAsyncStartupValidator)}.");
        }

        if (validators.Length == 0)
        {
            throw new InvalidOperationException(
                $"No {nameof(IAsyncStartupValidator)} is registered; boot does not migrate unvalidated.");
        }

        foreach (var validator in validators)
        {
            await validator.ValidateAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
