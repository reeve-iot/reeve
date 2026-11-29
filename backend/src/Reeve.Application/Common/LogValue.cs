using System.Diagnostics.CodeAnalysis;

namespace Reeve.Application.Common;

/// <summary>
/// Makes a caller-supplied string safe to write into a log message: a carriage return or a line feed is written as
/// its escape (<c>\r</c>, <c>\n</c>), so a route value, a request field or a request path cannot start a forged log
/// line in a text sink. Wrap every value a request controls at the log call that writes it.
/// </summary>
public static class LogValue
{
    /// <remarks>
    /// Always ends in <see cref="string.Replace(string, string)"/>, which returns the same instance when there is
    /// nothing to replace; a shortcut around it would hide the sanitising from static analysis (CodeQL
    /// <c>cs/log-forging</c>).
    /// </remarks>
    [return: NotNullIfNotNull(nameof(value))]
    public static string? Safe(string? value) => value?.Replace("\r", "\\r").Replace("\n", "\\n");
}
