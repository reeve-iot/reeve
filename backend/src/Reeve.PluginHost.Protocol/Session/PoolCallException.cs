using System.Diagnostics.CodeAnalysis;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class PoolCallException : Exception
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public PoolCallException(string code, string message, IReadOnlyDictionary<string, string>? data = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Data = data is { Count: > 0 } ? new Dictionary<string, string>(data) : NoData;
    }

    public static PoolCallException Cut(string code, string message, IReadOnlyDictionary<string, string>? data) =>
        new(PoolCallLimits.CutCode(code), PoolCallLimits.CutMessage(message), PoolCallLimits.CutData(data));

    public string Code { get; }

    public new IReadOnlyDictionary<string, string> Data { get; }
}

public static class PoolCallCodes
{
    public const string TargetUnknown = "target_unknown";
    public const string HandlerFailed = "handler_failed";
    public const string DeadlineExceeded = "deadline_exceeded";
    public const string Busy = "busy";
    public const string RequestTooLarge = "request_too_large";
    public const string ResponseTooLarge = "response_too_large";
    public const string SessionEnded = "session_ended";
    public const string MalformedRequest = "malformed_request";
    public const string MalformedResponse = "malformed_response";
}

public static class PoolRequestMeta
{
    public const string Lane = "lane";
    public const string Binding = "binding";
    public const string Subject = "subject";
    public const string Type = "type";
    public const string Caller = "caller";
}

public static class PoolCallLimits
{
    public const int MaxOutstanding = 48;
    public const int MaxOutstandingPerOwner = 16;
    public const int MaxOutstandingPerWork = 32;
    public const int MaxUrgentOutstanding = 8;
    public const int MaxWorkloadFramesOutstanding = 8;
    public const int MaxQueuedPerOwner = 1024;
    public const int MaxErrorCodeLength = 128;
    public const int MaxErrorMessageLength = 2048;
    public const int MaxErrorDataEntries = 8;
    public const int MaxErrorDataKeyLength = 512;
    public const int MaxErrorDataValueLength = 512;
    public const int MaxConcurrentInbound = 72;

    public static string CutTo(string text, int maxLength) => PoolErrorLimits.Cut(text, maxLength);

    public static string CutCode(string code) => PoolErrorLimits.CutCode(code);

    public static Dictionary<string, string>? CutData(IReadOnlyDictionary<string, string>? data) => PoolErrorLimits.CutData(data);

    [return: NotNullIfNotNull(nameof(text))]
    public static string? CutMessage(string? text) => text is null ? null : PoolErrorLimits.Cut(text, MaxErrorMessageLength);
}
