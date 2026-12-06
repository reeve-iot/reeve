namespace Reeve.Contracts;

/// <summary>Settings the browser application needs before sign-in. Every field is public by design.</summary>
public sealed record ClientConfigResponse(FrontendErrorReportingResponse? ErrorReporting);

/// <summary>Present only when browser error reporting is switched on.</summary>
public sealed record FrontendErrorReportingResponse(string Dsn, string? Tunnel, string Environment, string Release);
