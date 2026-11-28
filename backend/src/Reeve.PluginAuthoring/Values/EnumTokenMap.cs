namespace Reeve.PluginAuthoring.Values;

/// <summary>Factory + fluent builder for an enum-token <see cref="ValueMap{TCanonical}"/> whose canonical side is
/// validated against a contract <c>*Tokens.All</c> set — vendor wire tokens are mapped to canonical tokens inside the plugin, and a vendor string can never be produced as a canonical value. A convenience layer, not a trust/enforcement boundary.</summary>
public static class EnumTokenMap
{
    /// <summary>Starts building an enum-token map whose canonical outputs are validated against
    /// <paramref name="canonicalTokens"/> (the capability's <c>*Tokens.All</c> set); any <see cref="Builder.Map"/> call with a target outside that set throws, as does an empty <paramref name="canonicalTokens"/>.</summary>
    public static Builder Validated(IReadOnlyCollection<string> canonicalTokens) => new(canonicalTokens);

    /// <summary>Starts building an enum-token map with no canonical-token validation. Prefer
    /// <see cref="Validated(IReadOnlyCollection{string})"/> so the canonical side is checked; use this only when no token set applies.</summary>
    public static Builder Unvalidated() => new(allowedCanonicalTokens: null);

    /// <summary>Fluent builder for an enum-token <see cref="ValueMap{TCanonical}"/> of <see cref="string"/> canonical tokens.</summary>
    public sealed class Builder
    {
        private readonly Dictionary<string, string> _forward = new(StringComparer.Ordinal);
        private readonly HashSet<string>? _allowedCanonicalTokens;

        internal Builder(IReadOnlyCollection<string>? allowedCanonicalTokens)
        {
            if (allowedCanonicalTokens is not null)
            {
                if (allowedCanonicalTokens.Count == 0)
                {
                    throw new ArgumentException(
                        "Canonical token set must not be empty; pass a *Tokens.All set.",
                        nameof(allowedCanonicalTokens));
                }

                _allowedCanonicalTokens = new HashSet<string>(allowedCanonicalTokens, StringComparer.Ordinal);
            }
        }

        /// <summary>Declares that vendor token <paramref name="vendorToken"/> maps to canonical token
        /// <paramref name="canonicalToken"/>, which must belong to the validated <c>*Tokens.All</c> set when validation is enabled. Throws if the canonical token is rejected, or the vendor token is already mapped.</summary>
        public Builder Map(string vendorToken, string canonicalToken)
        {
            ArgumentNullException.ThrowIfNull(vendorToken);
            ArgumentNullException.ThrowIfNull(canonicalToken);

            if (_allowedCanonicalTokens is not null && !_allowedCanonicalTokens.Contains(canonicalToken))
            {
                throw new ArgumentException(
                    $"'{canonicalToken}' is not a canonical token for this capability " +
                    $"(allowed: {string.Join(", ", _allowedCanonicalTokens)}). " +
                    "The canonical side of an enum map must be a *Tokens constant, never a vendor string.",
                    nameof(canonicalToken));
            }

            if (!_forward.TryAdd(vendorToken.Trim(), canonicalToken))
            {
                throw new ArgumentException(
                    $"Vendor token '{vendorToken}' is already mapped.", nameof(vendorToken));
            }

            return this;
        }

        /// <summary>Builds the immutable enum-token <see cref="ValueMap{TCanonical}"/>. Throws
        /// <see cref="InvalidOperationException"/> when no pairs were declared.</summary>
        public ValueMap<string> Build()
        {
            if (_forward.Count == 0)
            {
                throw new InvalidOperationException("An enum-token map must declare at least one vendor→canonical pair.");
            }

            return new ValueMap<string>(new Dictionary<string, string>(_forward, StringComparer.Ordinal));
        }
    }
}
