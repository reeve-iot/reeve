using System.Globalization;

namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolSiloName
{
    public const int MaxBuildLength = 100;

    private const string Prefix = "reeve-pool/";

    public static string Of(string build)
    {
        if (build.Length > MaxBuildLength)
        {
            throw new ArgumentException(
                $"The pool build is {build.Length} characters long and the silo name carries at most {MaxBuildLength}. Build the pool image with a shorter version.",
                nameof(build));
        }

        return Prefix + build + "/" + Random.Shared.Next(0x100000).ToString("x5", CultureInfo.InvariantCulture);
    }

    public static string? BuildOf(string siloName)
    {
        var end = siloName.LastIndexOf('/');
        return siloName.StartsWith(Prefix, StringComparison.Ordinal) && end >= Prefix.Length ? siloName[Prefix.Length..end] : null;
    }
}
