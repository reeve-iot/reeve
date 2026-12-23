using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed record NativeAnswer(string? Json, NativeError? Error);

internal sealed class NativeReply
{
    private static readonly HandleTable<NativeReply> Open = new();

    private readonly TaskCompletionSource<NativeAnswer> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action? settled;

    public NativeReply(Action? settled = null)
    {
        this.settled = settled;
        Handle = Open.Add(this);
    }

    public nint Handle { get; }

    public Task<NativeAnswer> Answer => answer.Task;

    public static bool TrySettle(nint handle, NativeAnswer answer)
    {
        if (Open.Take(handle) is not { } reply)
        {
            return false;
        }

        reply.settled?.Invoke();
        reply.answer.SetResult(answer);
        return true;
    }
}
