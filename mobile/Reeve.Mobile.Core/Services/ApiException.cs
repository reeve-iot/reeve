namespace Reeve.Mobile.Core.Services;

public class ApiException : Exception
{
    public ApiException(int statusCode, string message, string? errorCode = null, TimeSpan? retryAfter = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        RetryAfter = retryAfter;
    }

    public int StatusCode { get; }

    public bool IsDeviceNotFound => StatusCode == 404 && ErrorCode == "device.not-found";
    public string? ErrorCode { get; }
    public TimeSpan? RetryAfter { get; }
}
