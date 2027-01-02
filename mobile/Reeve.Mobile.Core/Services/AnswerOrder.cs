namespace Reeve.Mobile.Core.Services;

public sealed class AnswerOrder
{
    private long asked;
    private long applied;

    public long Ask() => ++asked;

    public bool Take(long ticket)
    {
        if (ticket < applied)
        {
            return false;
        }

        applied = ticket;
        return true;
    }
}
