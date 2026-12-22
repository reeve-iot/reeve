namespace Reeve.Application.Automations;

public sealed class WebhookUnavailableException(Exception innerException)
    : Exception("The webhook call could not be handled right now. Call again in a few seconds.", innerException)
{
    public const int RetryAfterSeconds = 5;
}
