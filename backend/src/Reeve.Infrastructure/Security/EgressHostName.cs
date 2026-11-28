using System.Globalization;

namespace Reeve.Infrastructure.Security;

internal static class EgressHostName
{
    private static readonly IdnMapping Idn = new();

    public static string Normalize(string host)
    {
        var name = host.Trim().Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (name.All(char.IsAscii)) return name;
        try
        {
            return Idn.GetAscii(name);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }
}
