namespace Reeve.Application.Authorization;

public static class WithheldText
{
    public const string Marker = "(details withheld)";

    public static string? Of(string? text) => string.IsNullOrEmpty(text) ? null : Marker;
}
