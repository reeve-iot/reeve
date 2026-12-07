using System.Collections.Generic;

namespace Reeve.Contracts;

/// <summary>A single log entry from the diagnostics endpoint. Property values are stringified so a caller can
/// grep them without walking a structured value graph.</summary>
public sealed record DiagnosticsLogEntryDto(
    DateTimeOffset TimestampUtc,
    string Level,
    string Message,
    string? Exception,
    IReadOnlyDictionary<string, string?> Properties);

/// <summary>Diagnostics log response. <see cref="Truncated"/> means more entries matched than fit, and the most
/// recent ones are returned — refine <c>since</c> to page back.</summary>
public sealed record DiagnosticsLogResponse(
    IReadOnlyList<DiagnosticsLogEntryDto> Lines,
    bool Truncated);
