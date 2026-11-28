namespace Reeve.Application.Versioning;

public readonly record struct SemVer(int Major, int Minor, int Patch, string? Prerelease = null)
    : IComparable<SemVer>
{
    public static bool TryParse(string? value, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var trimmed = value.Trim();
        if (trimmed.Length > 0 && (trimmed[0] is 'v' or 'V')) trimmed = trimmed[1..];

        var plus = trimmed.IndexOf('+');
        if (plus >= 0) trimmed = trimmed[..plus];

        string? prerelease = null;
        var dash = trimmed.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = trimmed[(dash + 1)..];
            trimmed = trimmed[..dash];
            if (string.IsNullOrEmpty(prerelease)) prerelease = null;
        }

        var parts = trimmed.Split('.');
        if (parts.Length is 0 or > 3) return false;

        int major = 0, minor = 0, patch = 0;
        if (!int.TryParse(parts[0], out major) || major < 0) return false;
        if (parts.Length >= 2 && (!int.TryParse(parts[1], out minor) || minor < 0)) return false;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0)) return false;

        version = new SemVer(major, minor, patch, prerelease);
        return true;
    }

    public int CompareTo(SemVer other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        var leftPre = string.IsNullOrEmpty(Prerelease);
        var rightPre = string.IsNullOrEmpty(other.Prerelease);
        if (leftPre && rightPre) return 0;
        if (leftPre) return 1;
        if (rightPre) return -1;
        return string.CompareOrdinal(Prerelease, other.Prerelease);
    }

    public static bool operator <(SemVer left, SemVer right) => left.CompareTo(right) < 0;
    public static bool operator >(SemVer left, SemVer right) => left.CompareTo(right) > 0;
    public static bool operator <=(SemVer left, SemVer right) => left.CompareTo(right) <= 0;
    public static bool operator >=(SemVer left, SemVer right) => left.CompareTo(right) >= 0;

    public override string ToString()
    {
        var core = $"{Major}.{Minor}.{Patch}";
        return string.IsNullOrEmpty(Prerelease) ? core : $"{core}-{Prerelease}";
    }
}
