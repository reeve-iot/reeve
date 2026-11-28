using System.Collections.Generic;

namespace Reeve.Api.Diagnostics;

public sealed record DiagnosticsLogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Message,
    string? Exception,
    IReadOnlyDictionary<string, string?> Properties,
    int SizeBytes);
