namespace Reeve.Mobile.Core.Services;

public sealed class SubscriptionLogic
{
    private Func<Task>? _work;
    private bool _isRequested;
    private readonly object _lock = new();
    private readonly Func<Func<Task>, Task> _start;

    public SubscriptionLogic(Func<Func<Task>, Task>? start = null) => _start = start ?? (work => Task.Run(work));

    public bool IsCancelled { get; private set; }

    public void SetWork(Func<Task> work)
    {
        lock (_lock)
        {
            _work = work;
            if (_isRequested && !IsCancelled)
            {
                _ = _start(_work);
            }
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            IsCancelled = true;
        }
    }

    public void Request(long n)
    {
        if (n <= 0) return;
        lock (_lock)
        {
            if (!_isRequested)
            {
                _isRequested = true;
                if (_work != null && !IsCancelled)
                {
                    _ = _start(_work);
                }
            }
        }
    }
}
