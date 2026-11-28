using System.Globalization;

namespace Reeve.Mobile.Core.Household;

public static class HomeGreeting
{
    public static string For(DateTimeOffset local) => local.Hour switch
    {
        >= 5 and < 12 => "Good morning",
        >= 12 and < 18 => "Good afternoon",
        >= 18 and < 22 => "Good evening",
        _ => "Good night",
    };

    public static string DateLine(DateTimeOffset local) =>
        local.ToString("ddd, MMM d", CultureInfo.InvariantCulture);
}
