using System.Collections.Concurrent;

namespace Reeve.PluginDev.Observe;

internal sealed class ObserveEffectException(string member) : InvalidOperationException(
    $"{member} causes an effect the owner's ingestor already caused; a replica's observer must apply state and stop.")
{
    public string Member { get; } = member;
}

internal sealed class ObserveEffects(bool refuse)
{
    private readonly ConcurrentQueue<string> _calls = new();

    public IReadOnlyList<string> Calls => [.. _calls];

    public string? First => _calls.TryPeek(out var member) ? member : null;

    public T Effect<T>(string member, T answer)
    {
        _calls.Enqueue(member);
        if (refuse) throw new ObserveEffectException(member);
        return answer;
    }

    public void Effect(string member) => Effect(member, 0);

    public Task EffectTask(string member) => Effect(member, Task.CompletedTask);

    public Task<T> EffectTask<T>(string member, T answer) => Effect(member, Task.FromResult(answer));

    public ValueTask EffectValueTask(string member) => Effect(member, ValueTask.CompletedTask);

    public ValueTask<T> EffectValueTask<T>(string member, T answer)
    {
        Effect(member, 0);
        return ValueTask.FromResult(answer);
    }
}
