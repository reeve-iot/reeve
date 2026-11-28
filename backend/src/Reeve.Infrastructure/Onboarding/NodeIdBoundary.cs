namespace Reeve.Infrastructure.Onboarding;

internal static class NodeIdBoundary
{
    private static readonly char[] Delimiters = { '/', '-', '_', ':', '.' };

    public static bool Matches(string externalId, string nodeId)
    {
        if (string.Equals(externalId, nodeId, StringComparison.Ordinal))
        {
            return true;
        }

        return externalId.Length > nodeId.Length
               && externalId.StartsWith(nodeId, StringComparison.Ordinal)
               && Array.IndexOf(Delimiters, externalId[nodeId.Length]) >= 0;
    }
}
