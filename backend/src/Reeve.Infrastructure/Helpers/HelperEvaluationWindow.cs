namespace Reeve.Infrastructure.Helpers;

internal sealed class HelperEvaluationWindow
{
    private bool isRequested;
    private bool isEvaluating;
    private DateTimeOffset lastStart = DateTimeOffset.MinValue;
    private TimeSpan debounce;

    public DateTimeOffset? NextStart => isRequested && !isEvaluating ? lastStart + debounce : null;

    public void Request() => isRequested = true;

    public void Start(DateTimeOffset now)
    {
        isRequested = false;
        isEvaluating = true;
        lastStart = now;
    }

    public void End(TimeSpan debounceOfHelper)
    {
        debounce = debounceOfHelper;
        End();
    }

    public void End() => isEvaluating = false;
}
