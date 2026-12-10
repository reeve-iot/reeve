namespace Reeve.Mobile.Core.Services.Onboarding;

public enum ConsentAnswerKind
{
    Delivered,

    Abandoned,
}

public readonly record struct ConsentAnswer<TData>(ConsentAnswerKind Kind, int ResultCode, TData? Data);

public sealed class ConsentRequest<TData>
{
    internal ConsentRequest(int code, TaskCompletionSource<ConsentAnswer<TData>> source)
    {
        Code = code;
        Source = source;
    }

    public int Code { get; }

    public Task<ConsentAnswer<TData>> Answer => Source.Task;

    internal TaskCompletionSource<ConsentAnswer<TData>> Source { get; }

    internal CancellationTokenRegistration Registration { get; set; }
}

public sealed class ConsentLifetime<TData>(int codeBase, int codeMask = 0xFF)
{
    private readonly Lock gate = new();
    private ConsentRequest<TData>? current;
    private bool launched;
    private object? launcher;
    private int counter;

    public bool IsShowing
    {
        get
        {
            lock (gate)
            {
                return launched;
            }
        }
    }

    public ConsentRequest<TData>? Begin(CancellationToken ct)
    {
        lock (gate)
        {
            if (launched && launcher is null)
            {
                End(current!, new ConsentAnswer<TData>(ConsentAnswerKind.Abandoned, 0, default));
            }

            if (launched)
            {
                return null;
            }

            current?.Source.TrySetCanceled(CancellationToken.None);
            current?.Registration.Unregister();

            var source = new TaskCompletionSource<ConsentAnswer<TData>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = new ConsentRequest<TData>(codeBase | (counter++ % codeMask + 1), source);
            current = request;

            request.Registration = ct.Register(() =>
            {
                Forget(request);
                source.TrySetCanceled(ct);
            });
            return request;
        }
    }

    public bool TryLaunch(ConsentRequest<TData> request, object activity, bool activityEnding)
    {
        lock (gate)
        {
            if (current != request || activityEnding)
            {
                return false;
            }

            launched = true;
            launcher = activity;
            return true;
        }
    }

    public void LaunchFailed(ConsentRequest<TData> request)
    {
        lock (gate)
        {
            if (current == request)
            {
                launched = false;
                launcher = null;
            }
        }
    }

    public bool Deliver(int requestCode, int resultCode, TData? data)
    {
        if ((requestCode & ~codeMask) != codeBase || (requestCode & codeMask) == 0)
        {
            return false;
        }

        lock (gate)
        {
            if (launched && current?.Code == requestCode)
            {
                End(current, new ConsentAnswer<TData>(ConsentAnswerKind.Delivered, resultCode, data));
            }
        }

        return true;
    }

    public void ActivityCreated(object activity, bool restored)
    {
        lock (gate)
        {
            if (restored && launched && launcher is null)
            {
                launcher = activity;
            }
        }
    }

    public void ActivityDestroyed(object activity, bool permanent)
    {
        lock (gate)
        {
            if (!launched || !ReferenceEquals(launcher, activity))
            {
                return;
            }

            if (permanent)
            {
                End(current!, new ConsentAnswer<TData>(ConsentAnswerKind.Abandoned, 0, default));
            }
            else
            {
                launcher = null;
            }
        }
    }

    public void Release(ConsentRequest<TData> request)
    {
        lock (gate)
        {
            Forget(request);
        }
    }

    private void Forget(ConsentRequest<TData> request)
    {
        lock (gate)
        {
            if (current != request)
            {
                return;
            }

            request.Registration.Unregister();
            current = null;
            launched = false;
            launcher = null;
        }
    }

    private void End(ConsentRequest<TData> request, ConsentAnswer<TData> answer)
    {
        request.Source.TrySetResult(answer);
        Forget(request);
    }
}
