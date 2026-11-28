namespace Reeve.Infrastructure.Automations.Triggers;

public enum PlateMatchMode
{
    InList,

    NotInList,

    Any,
}

public static class PlateList
{
    public const int MaxPlates = 100;

    public const int MaxPlateLength = 16;

    public static readonly System.Text.RegularExpressions.Regex AllowedCharacters =
        new("^[A-Za-z0-9 -]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static IReadOnlyList<string> Lines(string? configured) => string.IsNullOrWhiteSpace(configured)
        ? []
        : configured.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();

    public static string Normalise(string? plate)
    {
        if (string.IsNullOrWhiteSpace(plate))
        {
            return string.Empty;
        }

        var kept = plate.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray();
        return new string(kept).ToUpperInvariant();
    }

    public static IReadOnlySet<string> Parse(string? configured)
    {
        var plates = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return plates;
        }

        foreach (var line in configured.Split('\n'))
        {
            var normalised = Normalise(line);
            if (normalised.Length > 0)
            {
                plates.Add(normalised);
            }
        }

        return plates;
    }

    public static PlateMatchMode ParseMode(string? configured)
    {
        TryParseMode(configured, out var mode);
        return mode;
    }

    public static bool TryParseMode(string? configured, out PlateMatchMode mode)
    {
        switch (configured?.Trim().ToLowerInvariant())
        {
            case "inlist":
                mode = PlateMatchMode.InList;
                return true;
            case "notinlist":
                mode = PlateMatchMode.NotInList;
                return true;
            case "any":
                mode = PlateMatchMode.Any;
                return true;
            default:
                mode = PlateMatchMode.InList;
                return false;
        }
    }
}
