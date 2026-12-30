namespace Reeve.Infrastructure.Helpers;

internal sealed class HelperEvaluationWindow(TimeProvider time)
{
    private bool isRequested;
    private bool isEvaluating;
    private long? lastStart;
    private TimeSpan debounce;
    private Dictionary<Guid, DateTimeOffset> lateInPass = [];
    private Dictionary<Guid, DateTimeOffset> lateInRequests = [];

    public TimeSpan? Wait => isRequested && !isEvaluating ? RestOfWindow() : null;

    public Dictionary<Guid, DateTimeOffset> LateReports() => new(lateInPass.Concat(lateInRequests)
        .GroupBy(late => late.Key, late => late.Value)
        .Select(late => KeyValuePair.Create(late.Key, late.Min())));

    public DateTimeOffset? LateReportAtUtc(IReadOnlySet<Guid>? freshDevices = null) => LateReports()
        .Where(late => freshDevices?.Contains(late.Key) is not true)
        .Min(late => (DateTimeOffset?)late.Value);

    public void Request(Guid? deviceOrHelperId = null, DateTimeOffset? lateReportAtUtc = null)
    {
        isRequested = true;
        if (deviceOrHelperId is not { } inputId)
        {
            return;
        }

        if (lateReportAtUtc is { } reportedAtUtc)
        {
            lateInRequests[inputId] = reportedAtUtc;
        }
        else
        {
            lateInRequests.Remove(inputId);
        }
    }

    public void Start()
    {
        isRequested = false;
        isEvaluating = true;
        lastStart = time.GetTimestamp();
        lateInPass = LateReports();
        lateInRequests = [];
    }

    public void End(TimeSpan debounceOfHelper)
    {
        debounce = debounceOfHelper;
        lateInPass = [];
        End();
    }

    public void End() => isEvaluating = false;

    private TimeSpan RestOfWindow()
    {
        var rest = lastStart is { } start ? debounce - time.GetElapsedTime(start) : TimeSpan.Zero;
        return rest > TimeSpan.Zero ? rest : TimeSpan.Zero;
    }
}
