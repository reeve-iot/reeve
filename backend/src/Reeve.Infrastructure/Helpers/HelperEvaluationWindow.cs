namespace Reeve.Infrastructure.Helpers;

internal sealed class HelperEvaluationWindow(TimeProvider time)
{
    private bool isRequested;
    private bool isEvaluating;
    private long? lastStart;
    private TimeSpan debounce;
    private DateTimeOffset? lateInPass;
    private DateTimeOffset? lateInRequests;

    public TimeSpan? Wait => isRequested && !isEvaluating ? RestOfWindow() : null;

    public DateTimeOffset? LateReportAtUtc => Earlier(lateInPass, lateInRequests);

    public void Request(DateTimeOffset? lateReportAtUtc = null)
    {
        isRequested = true;
        lateInRequests = Earlier(lateInRequests, lateReportAtUtc);
    }

    public void Start()
    {
        isRequested = false;
        isEvaluating = true;
        lastStart = time.GetTimestamp();
        lateInPass = LateReportAtUtc;
        lateInRequests = null;
    }

    public void End(TimeSpan debounceOfHelper)
    {
        debounce = debounceOfHelper;
        lateInPass = null;
        End();
    }

    public void End() => isEvaluating = false;

    private static DateTimeOffset? Earlier(DateTimeOffset? one, DateTimeOffset? other) =>
        one is null || other < one ? other : one;

    private TimeSpan RestOfWindow()
    {
        var rest = lastStart is { } start ? debounce - time.GetElapsedTime(start) : TimeSpan.Zero;
        return rest > TimeSpan.Zero ? rest : TimeSpan.Zero;
    }
}
