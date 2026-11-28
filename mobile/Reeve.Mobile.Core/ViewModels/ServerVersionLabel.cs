namespace Reeve.Mobile.Core.ViewModels;

public static class ServerVersionLabel
{
    public const string Unavailable = "Unavailable";

    public static string Describe(string? version)
    {
        var number = version?.Split('+')[0].Trim();
        return string.IsNullOrEmpty(number) ? Unavailable : number;
    }
}
