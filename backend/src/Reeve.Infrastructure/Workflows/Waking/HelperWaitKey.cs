namespace Reeve.Infrastructure.Workflows.Waking;

internal static class HelperWaitKey
{
    private const string Prefix = "helper/";

    public static string Of(Guid helperId) => $"{Prefix}{helperId:D}";

    public static bool TryParse(string key, out Guid helperId)
    {
        helperId = Guid.Empty;
        return key.StartsWith(Prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(key.AsSpan(Prefix.Length), "D", out helperId);
    }
}
