namespace Reeve.Infrastructure.Automations.Triggers;

public static class SoundClassList
{
    private static readonly char[] EntrySeparators = [',', '\n'];

    public static IReadOnlySet<string> Parse(string? configured)
    {
        var classes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return classes;
        }

        foreach (var entry in configured.Split(EntrySeparators))
        {
            if (Normalise(entry) is { } name)
            {
                classes.Add(name);
            }
        }

        return classes;
    }

    public static string? Normalise(string? soundClass)
        => string.IsNullOrWhiteSpace(soundClass) ? null : soundClass.Trim();
}
