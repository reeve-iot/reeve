namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolSiloName
{
    public const int MaxBuildLength = 100;

    private const string Prefix = "reeve-pool/";

    public static string Of(string build) => Prefix + Cut(build);

    public static string? BuildOf(string siloName) =>
        siloName.StartsWith(Prefix, StringComparison.Ordinal) ? siloName[Prefix.Length..] : null;

    public static string Cut(string build) => build.Length > MaxBuildLength ? build[..MaxBuildLength] : build;
}
