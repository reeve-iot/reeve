namespace Reeve.PluginHost.Protocol.Session;

public sealed class PoolCallException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class PoolCallCodes
{
    public const string TargetUnknown = "target_unknown";
    public const string HandlerFailed = "handler_failed";
    public const string DeadlineExceeded = "deadline_exceeded";
    public const string Busy = "busy";
    public const string ResponseTooLarge = "response_too_large";
    public const string SessionEnded = "session_ended";
    public const string MalformedRequest = "malformed_request";
    public const string MalformedResponse = "malformed_response";
}

public static class PoolRequestMeta
{
    public const string Lane = "lane";
}

public static class PoolCallLimits
{
    public const int MaxOutstanding = 48;
    public const int MaxErrorMessageLength = 2048;
}
