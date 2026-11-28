namespace Reeve.Api.Telemetry;

public sealed partial class ErrorReportingOptions
{
    public const string SectionName = "ErrorReporting";

    public string Environment { get; set; } = "production";

    public ErrorReportingTarget Backend { get; set; } = new();

    public FrontendErrorReportingTarget Frontend { get; set; } = new();

    public static ErrorReportingOptions Read(IConfiguration configuration)
    {
        var options = configuration.GetSection(SectionName).Get<ErrorReportingOptions>() ?? new ErrorReportingOptions();
        var problems = options.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException($"{SectionName} is misconfigured: {string.Join(" ", problems)}");
        return options;
    }

    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Environment))
            problems.Add("Environment must not be empty.");
        Backend.Validate(nameof(Backend), problems);
        Frontend.Validate(nameof(Frontend), problems);
        if (!string.IsNullOrWhiteSpace(Frontend.Tunnel) && !IsSameOriginPath(Frontend.Tunnel))
            problems.Add("Frontend.Tunnel must be a path on the application's own host, starting with a single '/'.");
        if (Uri.TryCreate(Frontend.Dsn, UriKind.Absolute, out var dsn) && dsn.UserInfo.Length > 0
            && !BrowserKey().IsMatch(dsn.UserInfo))
            problems.Add("Frontend.Dsn key must be letters, digits and '_' only; the browser SDK refuses any other key.");
        return problems;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\w+(:\w*)?$")]
    private static partial System.Text.RegularExpressions.Regex BrowserKey();

    private static bool IsSameOriginPath(string value) =>
        value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal) && !value.Contains('\\')
        && Uri.TryCreate(value, UriKind.Relative, out _);
}

public class ErrorReportingTarget
{
    public bool Enabled { get; set; }

    public string? Dsn { get; set; }

    internal void Validate(string name, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(Dsn))
        {
            if (Enabled) problems.Add($"{name}.Enabled needs {name}.Dsn.");
            return;
        }

        if (!IsDsn(Dsn))
            problems.Add($"{name}.Dsn must look like https://<key>@<host>/<project>.");
    }

    private static bool IsDsn(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && !string.IsNullOrEmpty(uri.UserInfo)
        && uri.AbsolutePath.Trim('/').Length > 0;
}

public sealed class FrontendErrorReportingTarget : ErrorReportingTarget
{
    public string? Tunnel { get; set; }
}
