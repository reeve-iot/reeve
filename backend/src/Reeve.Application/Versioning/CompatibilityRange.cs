namespace Reeve.Application.Versioning;

public readonly record struct CompatibilityRange(SemVer? MinInclusive, SemVer? MaxExclusive)
{
    public bool IsConstrained => MinInclusive is not null || MaxExclusive is not null;

    public bool Includes(SemVer version)
    {
        if (MinInclusive is { } min && version < min) return false;
        if (MaxExclusive is { } max && version >= max) return false;
        return true;
    }

    public static CompatibilityRange Parse(string? minInclusive, string? maxExclusive)
    {
        SemVer? min = SemVer.TryParse(minInclusive, out var lo) ? lo : null;
        SemVer? max = SemVer.TryParse(maxExclusive, out var hi) ? hi : null;
        return new CompatibilityRange(min, max);
    }
}
