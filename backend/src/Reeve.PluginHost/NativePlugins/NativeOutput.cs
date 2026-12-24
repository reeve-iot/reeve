using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Link;

namespace Reeve.PluginHost.NativePlugins;

internal sealed partial class NativeOutput(string plugin, TimeProvider clock, ILogger logger)
{
    public const int LinesPerWindow = 20;
    public const int LineLength = 500;

    public static readonly TimeSpan Window = LogWindow.Length;

    private const int LastErrorCount = 5;

    private readonly Lock gate = new();
    private readonly Queue<string> lastErrors = [];
    private readonly LogWindow window = new(clock, LinesPerWindow);

    public IReadOnlyList<string> LastErrors
    {
        get
        {
            lock (gate)
            {
                return [.. lastErrors];
            }
        }
    }

    public Task ReadAsync(TextReader reader, CancellationToken cancellationToken = default) => ReadAsync(reader, Log, cancellationToken);

    public Task ReadErrorsAsync(TextReader reader, CancellationToken cancellationToken = default) => ReadAsync(reader, Keep, cancellationToken);

    private static async Task ReadAsync(TextReader reader, Action<string> take, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        while (await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is > 0 and var read)
        {
            foreach (var character in buffer.AsSpan(0, read))
            {
                if (character == '\n')
                {
                    Take();
                }
                else if (line.Length < LineLength)
                {
                    line.Append(character);
                }
            }
        }

        Take();

        void Take()
        {
            var text = line.ToString().TrimEnd();
            line.Clear();
            if (text.Length > 0)
            {
                take(text);
            }
        }
    }

    private void Keep(string line)
    {
        lock (gate)
        {
            lastErrors.Enqueue(line);
            if (lastErrors.Count > LastErrorCount)
            {
                lastErrors.Dequeue();
            }
        }

        Log(line);
    }

    private void Log(string line)
    {
        if (!window.TryEnter(out var missed))
        {
            return;
        }

        if (missed > 0)
        {
            LogLeftOut(logger, plugin, missed);
        }

        LogLine(logger, plugin, line);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Plugin}: {Line}")]
    private static partial void LogLine(ILogger logger, string plugin, string line);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Plugin}: {Count} lines were left out.")]
    private static partial void LogLeftOut(ILogger logger, string plugin, int count);
}
