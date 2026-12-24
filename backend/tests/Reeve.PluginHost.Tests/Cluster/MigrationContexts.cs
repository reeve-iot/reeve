using System.Diagnostics.CodeAnalysis;
using System.Buffers;
using Orleans.Runtime;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed class HeldDehydrationContext : IDehydrationContext
{
    private readonly Dictionary<string, object> values = [];

    public IEnumerable<string> Keys => values.Keys;

    public IReadOnlyDictionary<string, object> Values => values;

    public void AddBytes(string key, ReadOnlySpan<byte> value) => values[key] = value.ToArray();

    public void AddBytes<T>(string key, Action<T, IBufferWriter<byte>> valueWriter, T value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        valueWriter(value, buffer);
        values[key] = buffer.WrittenSpan.ToArray();
    }

    public bool TryAddValue<T>(string key, T? value)
    {
        if (values.ContainsKey(key) || value is null)
        {
            return false;
        }

        values[key] = value;
        return true;
    }
}

internal sealed class HeldRehydrationContext(IReadOnlyDictionary<string, object> values, bool unreadable = false) : IRehydrationContext
{
    public IEnumerable<string> Keys => values.Keys;

    public bool TryGetBytes(string key, out ReadOnlySequence<byte> value)
    {
        if (values.TryGetValue(key, out var held) && held is byte[] bytes)
        {
            value = new ReadOnlySequence<byte>(bytes);
            return true;
        }

        value = default;
        return false;
    }

    public bool TryGetValue<T>(string key, [NotNullWhen(true)] out T? value)
    {
        if (unreadable && values.ContainsKey(key))
        {
            throw new InvalidOperationException("The held value cannot be deserialised.");
        }

        if (values.TryGetValue(key, out var held) && held is T typed)
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }

    public static HeldRehydrationContext Of(HeldDehydrationContext written, bool unreadable = false) => new(written.Values, unreadable);
}
