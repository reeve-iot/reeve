namespace Reeve.Infrastructure.Cameras.MediaPlane;

public static class MediaPlaneHeldAddress
{
    private const string Redacted = "<redacted>";
    private const string SchemeMark = "://";

    public static bool HidesCredentials(string held) =>
        UserInfo(held) is { } userInfo && userInfo.Contains(Redacted, StringComparison.Ordinal);

    public static bool SameButForCredentials(string held, string pullAddress) =>
        string.Equals(WithoutUserInfo(held), WithoutUserInfo(pullAddress), StringComparison.Ordinal);

    private static string? UserInfo(string address)
    {
        var (start, at) = UserInfoBounds(address);
        return at < 0 ? null : address[start..at];
    }

    private static string WithoutUserInfo(string address)
    {
        var (start, at) = UserInfoBounds(address);
        return at < 0 ? address : string.Concat(address.AsSpan(0, start), address.AsSpan(at + 1));
    }

    private static (int Start, int At) UserInfoBounds(string address)
    {
        var mark = address.IndexOf(SchemeMark, StringComparison.Ordinal);
        if (mark < 0)
        {
            return (0, -1);
        }

        var start = mark + SchemeMark.Length;
        var authorityEnd = address.IndexOfAny(['/', '?', '#'], start);
        var authority = authorityEnd < 0 ? address.AsSpan(start) : address.AsSpan(start, authorityEnd - start);
        var at = authority.LastIndexOf('@');
        return at < 0 ? (start, -1) : (start, start + at);
    }
}
