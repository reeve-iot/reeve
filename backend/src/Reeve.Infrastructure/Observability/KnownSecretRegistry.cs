using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Diagnostics.Metrics;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Observability;

public sealed class KnownSecretRegistry : IKnownSecretRegistry
{
    public const string MeterName = "Reeve.Infrastructure.Observability";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> OversizedObservedRegistrations = Meter.CreateCounter<long>("reeve_known_secret_oversized_registrations_total");
    private const int EstimatedBytesPerPatternCharacter = 96;
    private const int EstimatedBytesPerPattern = 64;
    private readonly Lock gate = new();
    private readonly int minimumLength;
    private readonly TimeSpan rotationRetention;
    private readonly int maximumUnrotatedValues;
    private readonly TimeProvider timeProvider;
    private readonly HashSet<string> permanent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceValues> sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ObservedValue> observed = new(StringComparer.Ordinal);
    private volatile Node root = Build([]);
    private long nextExpirySweepUtcTicks;
    private readonly long maximumMemoryBytes;
    private readonly int maximumObservedValueBytes;

    public KnownSecretRegistry(
        int minimumLength = 8,
        TimeSpan? rotationRetention = null,
        int maximumUnrotatedValues = 20_000)
        : this(minimumLength, rotationRetention, maximumUnrotatedValues, 32L * 1024 * 1024, 16 * 1024, TimeProvider.System)
    {
    }

    public KnownSecretRegistry(KnownSecretRegistryOptions options)
        : this(options.MinimumLength, options.RotationRetention, options.MaximumValues, options.MaximumMemoryBytes, options.MaximumObservedValueBytes, TimeProvider.System)
    {
    }

    public KnownSecretRegistry(
        int minimumLength,
        TimeSpan? rotationRetention,
        int maximumUnrotatedValues,
        TimeProvider timeProvider)
        : this(minimumLength, rotationRetention, maximumUnrotatedValues, 32L * 1024 * 1024, 16 * 1024, timeProvider)
    {
    }

    private KnownSecretRegistry(int minimumLength, TimeSpan? rotationRetention, int maximumUnrotatedValues, long maximumMemoryBytes, int maximumObservedValueBytes, TimeProvider timeProvider)
    {
        this.minimumLength = minimumLength > 0 ? minimumLength : throw new ArgumentOutOfRangeException(nameof(minimumLength));
        this.rotationRetention = rotationRetention ?? TimeSpan.FromHours(24);
        this.maximumUnrotatedValues = maximumUnrotatedValues > 0
            ? maximumUnrotatedValues
            : throw new ArgumentOutOfRangeException(nameof(maximumUnrotatedValues));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.maximumMemoryBytes = maximumMemoryBytes > 0 ? maximumMemoryBytes : throw new ArgumentOutOfRangeException(nameof(maximumMemoryBytes));
        this.maximumObservedValueBytes = maximumObservedValueBytes > 0 ? maximumObservedValueBytes : throw new ArgumentOutOfRangeException(nameof(maximumObservedValueBytes));
    }

    public void Register(string? value)
    {
        if (!IsEligible(value))
            return;
        var size = Encoding.UTF8.GetByteCount(value!);
        var estimatedBytes = EstimateMatcherBytes(value!);
        if (size > maximumObservedValueBytes || estimatedBytes > maximumMemoryBytes / 64)
        {
            OversizedObservedRegistrations.Add(1);
            return;
        }
        lock (gate)
        {
            if (IsProtected(value!))
                return;
            var now = timeProvider.GetUtcNow();
            var changed = !observed.ContainsKey(value!);
            observed[value!] = new ObservedValue(now, estimatedBytes);
            while (observed.Count > maximumUnrotatedValues || EstimatedObservedBytes() > maximumMemoryBytes)
            {
                var oldest = observed.MinBy(pair => pair.Value.LastRegisteredUtc).Key;
                observed.Remove(oldest);
                changed = true;
            }
            if (changed)
                Rebuild();
        }
    }

    public void Register(string sourceKey, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceKey);
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            var changed = false;
            if (now.UtcTicks >= Volatile.Read(ref nextExpirySweepUtcTicks))
            {
                Volatile.Write(ref nextExpirySweepUtcTicks, now.UtcTicks + TimeSpan.FromSeconds(30).Ticks);
                changed = PruneExpired(now);
            }
            var nextValue = IsEligible(value) ? value : null;
            if (nextValue is not null)
                changed |= observed.Remove(nextValue);
            if (!sources.TryGetValue(sourceKey, out var source))
            {
                if (nextValue is null)
                {
                    if (changed)
                        Rebuild();
                    return;
                }
                sources[sourceKey] = source = new SourceValues();
            }
            if (!StringComparer.Ordinal.Equals(source.Current, nextValue))
            {
                if (source.Current is not null)
                    source.Retained[source.Current] = now + rotationRetention;
                if (nextValue is not null)
                    source.Retained.Remove(nextValue);
                source.Current = nextValue;
                source.LastUpdatedUtc = now;
                changed = true;
            }
            if (changed)
                Rebuild();
        }
    }

    public void RegisterPermanent(string? value)
    {
        if (!IsEligible(value))
            return;
        lock (gate)
        {
            var changed = permanent.Add(value!);
            changed |= observed.Remove(value!);
            if (changed)
                Rebuild();
        }
    }

    public string Mask(string value)
    {
        SweepExpiredIfDue();
        if (value.Length == 0)
            return value;
        var trie = root;
        if (!ContainsKnownSecret(value, trie))
            return value;
        var masked = MarkSecretCharacters(value, trie);
        return RenderMasked(value, masked);
    }

    private static Node Advance(Node trie, Node state, char c)
    {
        Node? next;
        while (true)
        {
            if (state.Next.TryGetValue(c, out next))
            {
                state = next;
                break;
            }
            if (state == trie)
                break;
            state = state.Failure!;
        }
        return state;
    }

    private static bool ContainsKnownSecret(string value, Node trie)
    {
        var state = trie;
        for (var i = 0; i < value.Length; i++)
        {
            state = Advance(trie, state, value[i]);
            if (state.Outputs.Count > 0)
                return true;
        }
        return false;
    }

    private static bool[] MarkSecretCharacters(string value, Node trie)
    {
        var masked = new bool[value.Length];
        var state = trie;
        for (var i = 0; i < value.Length; i++)
        {
            state = Advance(trie, state, value[i]);
            foreach (var length in state.Outputs)
                Array.Fill(masked, true, i - length + 1, length);
        }
        return masked;
    }

    private static string RenderMasked(string value, bool[] masked)
    {
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length;)
        {
            if (!masked[i])
                result.Append(value[i++]);
            else
            {
                result.Append("***");
                while (i < value.Length && masked[i]) i++;
            }
        }
        return result.ToString();
    }

    private bool IsEligible(string? value) => !string.IsNullOrEmpty(value) && value.Length >= minimumLength;

    private void SweepExpiredIfDue()
    {
        var nowTicks = timeProvider.GetUtcNow().UtcTicks;
        if (nowTicks < Volatile.Read(ref nextExpirySweepUtcTicks))
            return;
        lock (gate)
        {
            if (nowTicks < nextExpirySweepUtcTicks)
                return;
            Volatile.Write(ref nextExpirySweepUtcTicks, nowTicks + TimeSpan.FromSeconds(30).Ticks);
            if (PruneExpired(new DateTimeOffset(nowTicks, TimeSpan.Zero)))
                Rebuild();
        }
    }

    private bool PruneExpired(DateTimeOffset now)
    {
        var changed = false;
        foreach (var (key, source) in sources.ToArray())
        {
            foreach (var expired in source.Retained.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            {
                source.Retained.Remove(expired);
                changed = true;
            }
            if (source.Current is null && source.Retained.Count == 0)
            {
                sources.Remove(key);
                changed = true;
            }
        }
        return changed;
    }

    private void Rebuild()
    {
        var values = new HashSet<string>(permanent, StringComparer.Ordinal);
        values.UnionWith(observed.Keys);
        foreach (var source in sources.Values)
        {
            if (source.Current is not null)
                values.Add(source.Current);
            values.UnionWith(source.Retained.Keys);
        }
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
            patterns.UnionWith(CreatePatterns(value, minimumLength));
        root = Build(patterns);
    }

    private static string LowercasePercentEscapes(string value)
    {
        var chars = value.ToCharArray();
        var i = 0;
        while (i + 2 < chars.Length)
        {
            if (chars[i] == '%')
            {
                chars[i + 1] = char.ToLowerInvariant(chars[i + 1]);
                chars[i + 2] = char.ToLowerInvariant(chars[i + 2]);
                i += 3;
            }
            else
            {
                i++;
            }
        }
        return new string(chars);
    }

    private long EstimatedObservedBytes() => observed.Values.Sum(value => value.EstimatedBytes);

    private bool IsProtected(string value) => permanent.Contains(value)
        || sources.Values.Any(source => StringComparer.Ordinal.Equals(source.Current, value));

    private long EstimateMatcherBytes(string value)
    {
        var patterns = CreatePatterns(value, minimumLength);
        return patterns.Sum(pattern => (long)pattern.Length * EstimatedBytesPerPatternCharacter)
            + patterns.Count * (long)EstimatedBytesPerPattern
            + Encoding.UTF8.GetByteCount(value) * 2L;
    }

    private static HashSet<string> CreatePatterns(string value, int minimumLength)
    {
        var patterns = new HashSet<string>(StringComparer.Ordinal)
        {
            value,
            Uri.EscapeDataString(value),
            LowercasePercentEscapes(Uri.EscapeDataString(value)),
            System.Web.HttpUtility.UrlEncode(value),
            LowercasePercentEscapes(System.Web.HttpUtility.UrlEncode(value)),
            JsonSerializer.Serialize(value)[1..^1],
            JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
        };
        AddBase64Patterns(patterns, value, minimumLength);
        return patterns;
    }

    private static void AddBase64Patterns(HashSet<string> patterns, string value, int minimumLength)
    {
        var secret = Encoding.UTF8.GetBytes(value);
        var standalone = Convert.ToBase64String(secret);
        patterns.Add(standalone);
        patterns.Add(standalone.TrimEnd('='));
        for (var prefixLength = 0; prefixLength < 3; prefixLength++)
        {
            var payload = new byte[prefixLength + secret.Length + 2];
            secret.CopyTo(payload.AsSpan(prefixLength));
            var encoded = Convert.ToBase64String(payload);
            var start = (prefixLength * 8 + 5) / 6;
            var end = ((prefixLength + secret.Length) * 8) / 6;
            if (end <= start)
                continue;
            var core = encoded[start..end];
            if (core.Length < minimumLength)
                continue;
            patterns.Add(core);
            var url = core.Replace('+', '-').Replace('/', '_');
            patterns.Add(url);
        }
    }

    private sealed record ObservedValue(DateTimeOffset LastRegisteredUtc, long EstimatedBytes);

    private static Node Build(IEnumerable<string> patterns)
    {
        var root = new Node();
        foreach (var pattern in patterns)
        {
            var node = root;
            foreach (var c in pattern)
            {
                if (!node.Next.TryGetValue(c, out var child))
                    node.Next[c] = child = new Node();
                node = child;
            }
            node.Outputs.Add(pattern.Length);
        }
        var queue = new Queue<Node>();
        foreach (var child in root.Next.Values)
        {
            child.Failure = root;
            queue.Enqueue(child);
        }
        while (queue.TryDequeue(out var parent))
        {
            foreach (var (character, child) in parent.Next)
            {
                var failure = parent.Failure!;
                while (failure != root && !failure.Next.ContainsKey(character))
                    failure = failure.Failure!;
                child.Failure = failure.Next.GetValueOrDefault(character) ?? root;
                child.Outputs.AddRange(child.Failure.Outputs);
                queue.Enqueue(child);
            }
        }
        return root;
    }

    private sealed class SourceValues
    {
        public string? Current { get; set; }
        public DateTimeOffset LastUpdatedUtc { get; set; }
        public Dictionary<string, DateTimeOffset> Retained { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Node
    {
        public Dictionary<char, Node> Next { get; } = [];
        public List<int> Outputs { get; } = [];
        public Node? Failure { get; set; }
    }
}
