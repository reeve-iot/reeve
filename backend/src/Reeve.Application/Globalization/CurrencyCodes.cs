using System.Globalization;

namespace Reeve.Application.Globalization;

public static class CurrencyCodes
{
    private static readonly IReadOnlySet<string> Known = BuildKnownCurrencies();

    public static bool IsValid(string? code)
    {
        if (code is null || code.Length != 3)
        {
            return false;
        }

        foreach (var ch in code)
        {
            if (ch is < 'A' or > 'Z')
            {
                return false;
            }
        }

        return Known.Count == 0 || Known.Contains(code);
    }

    private static IReadOnlySet<string> BuildKnownCurrencies()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
            {
                try
                {
                    var symbol = new RegionInfo(culture.Name).ISOCurrencySymbol;
                    if (!string.IsNullOrEmpty(symbol))
                    {
                        set.Add(symbol);
                    }
                }
                catch (ArgumentException)
                {
                }
            }
        }
        catch (Exception)
        {
        }

        return set;
    }
}
