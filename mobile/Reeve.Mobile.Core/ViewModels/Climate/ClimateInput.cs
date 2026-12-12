using CommunityToolkit.Mvvm.ComponentModel;

namespace Reeve.Mobile.Core.ViewModels.Climate;

public sealed record ClimateSendResult(bool Accepted, string? Message = null);

public sealed class ClimateInput<T> : ObservableObject, IDisposable
{
    public const string NotAccepted = "The device did not accept the change.";

    private enum Phase
    {
        Idle,
        Editing,
        Sending,
        Settling,
    }

    private readonly Func<T, T, bool> same;
    private readonly Func<T, Task<ClimateSendResult>> send;
    private readonly Action<string?> notify;
    private readonly TimeProvider time;
    private readonly TimeSpan quiet;
    private readonly TimeSpan settle;

    private Phase phase = Phase.Idle;
    private int generation;
    private bool dragging;
    private bool disposed;
    private CancellationTokenSource? timers;
    private Task? lastSend;

    private T shown = default!;
    private T baseline = default!;
    private T reported = default!;
    private bool hasShown;
    private bool hasBaseline;
    private bool hasReported;

    public ClimateInput(
        Func<T, T, bool> same,
        Func<T, Task<ClimateSendResult>> send,
        Action<string?> notify,
        TimeProvider time,
        TimeSpan quiet,
        TimeSpan settle)
    {
        this.same = same;
        this.send = send;
        this.notify = notify;
        this.time = time;
        this.quiet = quiet;
        this.settle = settle;
    }

    public T Shown => shown;

    public bool HasValue => hasShown;

    public void Report(T value)
    {
        if (disposed)
        {
            return;
        }

        reported = value;
        hasReported = true;

        switch (phase)
        {
            case Phase.Idle:
                SetShown(value);
                break;
            case Phase.Settling when same(value, shown):
                EndSettling();
                break;
        }
    }

    public void Change(T value)
    {
        if (disposed || (hasShown && same(value, shown)))
        {
            return;
        }

        if (phase == Phase.Idle)
        {
            baseline = shown;
            hasBaseline = hasShown;
        }

        SetShown(value);
        phase = Phase.Editing;
        generation++;
        notify(null);
        Schedule();
    }

    public void Flush()
    {
        dragging = false;
        if (!disposed && phase == Phase.Editing)
        {
            Schedule(skipQuiet: true);
        }
    }

    public void BeginDrag() => dragging = true;

    public void EndDrag()
    {
        dragging = false;
        if (!disposed && phase == Phase.Editing)
        {
            Schedule();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        Flush();
        disposed = true;
        if (phase is not (Phase.Editing or Phase.Sending))
        {
            CancelTimers();
        }
    }

    private void SetPhase(Phase next) => phase = next;

    private void SetShown(T value)
    {
        if (hasShown && same(shown, value))
        {
            return;
        }

        shown = value;
        hasShown = true;
        OnPropertyChanged(nameof(Shown));
        OnPropertyChanged(nameof(HasValue));
    }

    private bool Current(int attempt) => attempt == generation;

    private void Schedule(bool skipQuiet = false)
    {
        CancelTimers();
        var source = timers = new CancellationTokenSource();
        _ = RunAsync(generation, skipQuiet, source.Token);
    }

    private void CancelTimers()
    {
        var source = timers;
        timers = null;
        if (source is null)
        {
            return;
        }

        source.Cancel();
        source.Dispose();
    }

    private void EndSettling()
    {
        generation++;
        CancelTimers();
        SetPhase(Phase.Idle);
    }

    private async Task RunAsync(int attempt, bool skipQuiet, CancellationToken token)
    {
        try
        {
            if (!skipQuiet && quiet > TimeSpan.Zero)
            {
                await Task.Delay(quiet, time, token);
            }

            if (!Current(attempt) || dragging)
            {
                return;
            }

            SetPhase(Phase.Sending);
            if (!await PreviousSendAllowsAsync(attempt, token))
            {
                return;
            }

            var sending = SendAsync(shown);
            lastSend = sending;
            var result = await sending;
            if (!ShouldSettle(attempt, result))
            {
                return;
            }

            await SettleAsync(attempt, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (Current(attempt))
            {
                Revert(null);
            }
        }
    }

    private async Task<bool> PreviousSendAllowsAsync(int attempt, CancellationToken token)
    {
        if (lastSend is { } previous)
        {
            await previous;
            if (!Current(attempt) || token.IsCancellationRequested)
            {
                return false;
            }
        }

        return true;
    }

    private bool ShouldSettle(int attempt, ClimateSendResult result)
    {
        if (!Current(attempt))
        {
            return false;
        }

        if (!result.Accepted)
        {
            Revert(result.Message);
            return false;
        }

        notify(result.Message);

        if (disposed || (hasReported && same(reported, shown)))
        {
            SetPhase(Phase.Idle);
            return false;
        }

        return true;
    }

    private async Task SettleAsync(int attempt, CancellationToken token)
    {
        SetPhase(Phase.Settling);
        await Task.Delay(settle, time, token);
        if (Current(attempt) && phase == Phase.Settling)
        {
            SetPhase(Phase.Idle);
            if (hasReported)
            {
                SetShown(reported);
            }
        }
    }

    private async Task<ClimateSendResult> SendAsync(T value)
    {
        try
        {
            return await send(value);
        }
        catch (Exception)
        {
            return new ClimateSendResult(false, NotAccepted);
        }
    }

    private void Revert(string? message)
    {
        SetPhase(Phase.Idle);
        Restore();
        notify(string.IsNullOrWhiteSpace(message) ? NotAccepted : message);
    }

    private void Restore()
    {
        if (hasReported)
        {
            SetShown(reported);
        }
        else if (hasBaseline)
        {
            SetShown(baseline);
        }
        else
        {
            shown = default!;
            hasShown = false;
            OnPropertyChanged(nameof(Shown));
            OnPropertyChanged(nameof(HasValue));
        }
    }
}
