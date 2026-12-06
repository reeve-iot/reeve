using System.Text;
using System.Threading.Channels;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed class PoolOutputPump
{
    internal const int MaxLineChars = 16 * 1024;
    internal const int MaxQueuedLines = 1024;
    private const int ReadBufferChars = 4096;

    private readonly Channel<string> lines = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxQueuedLines)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private readonly PoolOutputTail tail;
    private readonly TextReader reader;
    private readonly Action<string> onLine;
    private long droppedLines;

    internal PoolOutputPump(TextReader reader, Action<string> onLine, PoolOutputTail? tail = null)
    {
        this.tail = tail ?? new PoolOutputTail();
        this.reader = reader;
        this.onLine = onLine;
        ReadCompleted = Task.Run(ReadAsync);
        Completed = Task.Run(DeliverAsync);
    }

    internal Task ReadCompleted { get; }

    internal Task Completed { get; }

    internal IReadOnlyList<string> LastLines => tail.Snapshot();

    internal long DroppedLines => Interlocked.Read(ref droppedLines);

    private async Task ReadAsync()
    {
        var buffer = new char[ReadBufferChars];
        var line = new StringBuilder();
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                for (var index = 0; index < read; index++)
                {
                    var next = buffer[index];
                    if (next == '\n')
                    {
                        Enqueue(line);
                    }
                    else if (next != '\r' && line.Length < MaxLineChars)
                    {
                        line.Append(next);
                    }
                }
            }

            if (line.Length > 0)
            {
                Enqueue(line);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            lines.Writer.TryComplete();
        }
    }

    private void Enqueue(StringBuilder line)
    {
        var text = line.ToString();
        line.Clear();
        tail.Add(text);
        if (!lines.Writer.TryWrite(text))
        {
            Interlocked.Increment(ref droppedLines);
        }
    }

    private async Task DeliverAsync()
    {
        await foreach (var line in lines.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                onLine(line);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref droppedLines);
            }
        }
    }
}
