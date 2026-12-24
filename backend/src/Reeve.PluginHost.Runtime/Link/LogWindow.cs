namespace Reeve.PluginHost.Link;

internal sealed class LogWindow(TimeProvider clock, int lines)
{
    public const int TextLength = 2000;

    public static readonly TimeSpan Length = TimeSpan.FromSeconds(10);

    private readonly Lock gate = new();
    private DateTimeOffset end = DateTimeOffset.MinValue;
    private int logged;
    private int leftOut;

    public bool TryEnter(out int missed)
    {
        lock (gate)
        {
            missed = 0;
            var now = clock.GetUtcNow();
            if (now >= end)
            {
                end = now + Length;
                logged = 0;
            }

            if (logged == lines)
            {
                leftOut++;
                return false;
            }

            logged++;
            (missed, leftOut) = (leftOut, 0);
            return true;
        }
    }
}
