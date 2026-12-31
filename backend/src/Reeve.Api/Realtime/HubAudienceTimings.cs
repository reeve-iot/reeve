namespace Reeve.Api.Realtime;

internal static class HubAudienceTimings
{
    public static readonly TimeSpan ConnectionWait = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
}
