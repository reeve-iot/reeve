namespace Reeve.Infrastructure.Helpers;

internal sealed class HelperEvaluationWindow(TimeProvider time)
{
    private bool isRequested;
    private bool isEvaluating;
    private long? lastStart;
    private TimeSpan debounce;

    public TimeSpan? Wait => isRequested && !isEvaluating ? RestOfWindow() : null;

    public void Request() => isRequested = true;

    public void Start()
    {
        isRequested = false;
        isEvaluating = true;
        lastStart = time.GetTimestamp();
    }

    public void End(TimeSpan debounceOfHelper)
    {
        debounce = debounceOfHelper;
        End();
    }

    public void End() => isEvaluating = false;

    private TimeSpan RestOfWindow()
    {
        var rest = lastStart is { } start ? debounce - time.GetElapsedTime(start) : TimeSpan.Zero;
        return rest > TimeSpan.Zero ? rest : TimeSpan.Zero;
    }
}
