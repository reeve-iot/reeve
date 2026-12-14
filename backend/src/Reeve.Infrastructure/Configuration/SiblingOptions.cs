using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

internal static class SiblingOptions
{
    internal static bool TryRead<T>(this IOptions<T> options, out T value)
        where T : class
    {
        try
        {
            value = options.Value;
            return true;
        }
        catch (OptionsValidationException)
        {
            value = null!;
            return false;
        }
    }
}
