namespace Reeve.Mobile.Core.ViewModels.Climate;

public sealed class DialGesture
{
    public const double Slop = 8d;

    public const double DeadCentre = 24d;

    private enum State
    {
        Idle,
        Pressed,
        Dragging,
    }

    private readonly Action begin;
    private readonly Action<double> aim;
    private readonly Action end;
    private readonly Action abandon;
    private State state;
    private double originX;
    private double originY;

    public DialGesture(Action begin, Action<double> aim, Action end, Action abandon)
    {
        this.begin = begin;
        this.aim = aim;
        this.end = end;
        this.abandon = abandon;
    }

    public bool IsActive => state != State.Idle;

    public void Down(double x, double y)
    {
        if (state != State.Idle)
        {
            Cancel();
        }

        state = State.Pressed;
        originX = x;
        originY = y;
        begin();
    }

    public void Move(double x, double y)
    {
        if (state == State.Idle)
        {
            return;
        }

        if (state == State.Pressed && Math.Sqrt(Math.Pow(x - originX, 2) + Math.Pow(y - originY, 2)) < Slop)
        {
            return;
        }

        state = State.Dragging;
        Aim(x, y);
    }

    public void Up(double x, double y)
    {
        if (state == State.Idle)
        {
            return;
        }

        Aim(x, y);
        state = State.Idle;
        end();
    }

    public void Cancel()
    {
        if (state == State.Idle)
        {
            return;
        }

        state = State.Idle;
        abandon();
    }

    private void Aim(double x, double y)
    {
        if ((x * x) + (y * y) >= DeadCentre * DeadCentre)
        {
            aim(Math.Atan2(y, x) * 180d / Math.PI);
        }
    }
}
