using System.Text.RegularExpressions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed partial class AreaNaming
{
    public const string SelectedAreasKey = "vacuum.selectedAreas";
    public const string CurrentAreaKey = "vacuum.currentArea";
    public const string FallbackLabel = "Unnamed area";

    public static readonly AreaNaming Unlabelled = new([], null);

    private readonly IReadOnlyList<string> pool;
    private readonly IReadOnlyDictionary<string, string>? labels;

    private AreaNaming(IReadOnlyList<string> pool, IReadOnlyDictionary<string, string>? labels)
    {
        this.pool = pool;
        this.labels = labels;
    }

    public static AreaNaming From(CapabilityAvailabilityDescriptor? descriptor, IReadOnlyDictionary<string, string>? labels)
    {
        var offered = descriptor?.Capabilities
            .FirstOrDefault(capability => capability.Key == SelectedAreasKey && capability.Kind == CapabilityKind.TokenSet)
            ?.AllowedTokens;
        return new AreaNaming(offered ?? [], labels);
    }

    public static bool IsAreaKey(string key) => key is SelectedAreasKey or CurrentAreaKey;

    public static bool IsUnnamed(string area) => UnnamedPattern().IsMatch(area.Trim());

    public bool IsFallbackNamed(string area) => IsUnnamed(area) && LabelFor(area) is null;

    public string NameOf(string area)
    {
        var position = pool.ToList().IndexOf(area);
        return position >= 0
            ? Names(pool)[position]
            : Names([.. pool, area])[^1];
    }

    private List<string> Names(IReadOnlyList<string> areas)
    {
        var unnamed = areas.Count(IsUnnamed);
        var seen = 0;
        var names = new List<string>(areas.Count);
        foreach (var area in areas)
        {
            var label = LabelFor(area);
            if (!IsUnnamed(area))
            {
                names.Add(label ?? area);
                continue;
            }

            seen++;
            names.Add(label ?? (unnamed > 1 ? $"{FallbackLabel} {seen}" : FallbackLabel));
        }

        return names;
    }

    private string? LabelFor(string area)
        => labels is not null && labels.TryGetValue(area, out var label) ? label : null;

    [GeneratedRegex(@"^(area\s*)?[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnnamedPattern();
}
