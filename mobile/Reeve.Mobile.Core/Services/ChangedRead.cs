namespace Reeve.Mobile.Core.Services;

public static class ChangedRead
{
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(5);

    public static async Task OnceMoreAsync(Func<Task> read, TimeProvider timeProvider)
    {
        try
        {
            await read();
        }
        catch (Exception)
        {
            await Task.Delay(RepeatAfter, timeProvider);
            await read();
        }
    }
}
