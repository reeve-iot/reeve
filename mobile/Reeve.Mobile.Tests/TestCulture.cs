using System.Globalization;
using System.Runtime.CompilerServices;

namespace Reeve.Mobile.Tests;

internal static class TestCulture
{
    [ModuleInitializer]
    internal static void UseInvariantByDefault()
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    internal static T With<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
