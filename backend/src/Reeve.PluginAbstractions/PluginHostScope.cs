namespace Reeve.PluginAbstractions;

/// <summary>The single normalization rule for plugin network-egress host scoping. DENY-BY-DEFAULT: empty means
/// <see cref="DenyAll"/>, the inverse of the device-type scope. Holds RAW string tokens only.</summary>
public sealed class PluginHostScope
{
    /// <summary>The reserved sole-entry sentinel token meaning <see cref="AllowAnyHost"/> ("any public host").</summary>
    public const string AnyHostToken = "*";

    /// <summary>Sentinel: an empty granted set means DENY ALL — an absent/empty host axis fails CLOSED.</summary>
    public static readonly PluginHostScope DenyAll = new(allowAnyHost: false, Array.Empty<string>());

    private readonly string[] tokens;

    private PluginHostScope(bool allowAnyHost, IReadOnlyCollection<string> rawTokens)
    {
        AllowAnyHost = allowAnyHost;
        tokens = rawTokens is null ? Array.Empty<string>() : rawTokens.ToArray();
    }

    /// <summary>True when the granted set is exactly the <see cref="AnyHostToken"/> sentinel. When true,
    /// <see cref="Tokens"/> is empty (the "*" sentinel is not a pattern).</summary>
    public bool AllowAnyHost { get; }

    /// <summary>The RAW granted host tokens (EXCLUDING the "*" sentinel), parsed into SsrfHostPattern at
    /// enforcement time. Empty when <see cref="AllowAnyHost"/> or <see cref="DenyAll"/>.</summary>
    public IReadOnlyList<string> Tokens => tokens;

    /// <summary>Builds a scope from raw tokens. <c>["*"]</c> means any host, null/empty means <see cref="DenyAll"/>.
    /// Grammar validation happens in Infrastructure; this only applies deny-by-default and the "*" sentinel.</summary>
    public static PluginHostScope FromTokens(IEnumerable<string>? tokens)
    {
        if (tokens is null) return DenyAll;
        var cleaned = tokens.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
        if (cleaned.Length == 0) return DenyAll;
        if (cleaned.Any(t => t == AnyHostToken))
            return new PluginHostScope(allowAnyHost: true, Array.Empty<string>());
        return new PluginHostScope(allowAnyHost: false, cleaned.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <summary>The single host clamp. Intersects the RAW token sets so <c>granted is a subset of requested</c>:
    /// an empty intersection means <see cref="DenyAll"/>, NEVER all. Tokens match regardless of case, and each kept
    /// token takes the requested set's spelling.</summary>
    public static PluginHostScope Clamp(IReadOnlyCollection<string>? granted, IReadOnlyCollection<string>? requested)
    {
        if (granted is null || granted.Count == 0 || requested is null || requested.Count == 0)
            return DenyAll;
        var requestedSpelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in requested)
            requestedSpelling.TryAdd(token, token);
        return FromTokens(granted.Select(token => requestedSpelling.GetValueOrDefault(token)).OfType<string>().ToArray());
    }
}
