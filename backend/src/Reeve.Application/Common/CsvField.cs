namespace Reeve.Application.Common;

public static class CsvField
{
    public static string Neutralize(string? field)
    {
        if (string.IsNullOrEmpty(field))
            return string.Empty;

        var value = field;
        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;

        return value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }
}
