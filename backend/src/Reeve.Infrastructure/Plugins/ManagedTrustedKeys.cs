using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Plugins;

public sealed class ManagedTrustedKeysOptions
{
    public const string SectionName = "TrustedKeys";

    public List<ManagedTrustedKeyOptions> Trusted { get; set; } = [];

    public List<ManagedRevokedKeyOptions> Revoked { get; set; } = [];
}

public sealed class ManagedTrustedKeyOptions
{
    public string? Key { get; set; }

    public string? Signer { get; set; }

    public string? Note { get; set; }
}

public sealed class ManagedRevokedKeyOptions
{
    public string? Key { get; set; }
}

public static partial class ManagedTrustedKeys
{
    public const int MaxSignerLength = 200;

    public const int MaxNoteLength = 500;

    public static ManagedFeatureBinding<ManagedTrustedKeysOptions, TrustedKeysConfig> Binding { get; } = new(
        ManagedTrustedKeysOptions.SectionName,
        Validate,
        Build,
        Changed,
        (section, _) => section.Get<ManagedTrustedKeysOptions>() ?? new ManagedTrustedKeysOptions(),
        applied: Applied);

    public static IServiceCollection AddTrustedKeys(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ITrustedKeysRevalidationLedger, RuntimeSettingsTrustedKeysRevalidationLedger>();
        services.AddSingleton<ITrustedKeysRevalidationSignal>(sp => new TrustedKeysRevalidationSignal(
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IClusterBus>()));
        if (services.AddManagedSection(configuration, FeatureKeys.TrustedKeys, ManagedTrustedKeysOptions.SectionName))
        {
            services.AddManagedFeatureConfig(FeatureKeys.TrustedKeys, configuration, Binding);
            services.AddSingleton<ITrustedKeysSource>(sp => new ManagedTrustedKeysSource(
                sp.GetRequiredService<IFeatureConfig<TrustedKeysConfig>>()));
        }
        else
        {
            services.AddTableBackedFeatureConfig<TrustedKeysConfig>(FeatureKeys.TrustedKeys);
            services.AddSingleton<ITrustedKeysSource, DatabaseTrustedKeysSource>();
        }

        return services;
    }

    public static IReadOnlyList<string> Validate(ManagedTrustedKeysOptions options)
    {
        var problems = new List<string>();
        var trustedAt = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < options.Trusted.Count; index++)
        {
            var entry = options.Trusted[index];
            var key = KeyProblem($"Trusted:{index}:Key", entry.Key, problems);
            if (key is not null && !trustedAt.TryAdd(key, index))
                problems.Add($"Trusted:{index}:Key repeats Trusted:{trustedAt[key]}:Key");
            TextProblem($"Trusted:{index}:Signer", entry.Signer, MaxSignerLength, problems);
            TextProblem($"Trusted:{index}:Note", entry.Note, MaxNoteLength, problems);
        }

        var revokedAt = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < options.Revoked.Count; index++)
        {
            var key = KeyProblem($"Revoked:{index}:Key", options.Revoked[index].Key, problems);
            if (key is null) continue;
            if (!revokedAt.TryAdd(key, index))
                problems.Add($"Revoked:{index}:Key repeats Revoked:{revokedAt[key]}:Key");
            if (trustedAt.TryGetValue(key, out var trusted))
                problems.Add($"Revoked:{index}:Key is also listed in Trusted:{trusted}:Key");
        }

        return problems;
    }

    public static TrustedKeysConfig Build(ManagedTrustedKeysOptions options) => new(
        options.Trusted.Select(entry => new TrustedKeyEntry(
            entry.Key!.Trim(),
            string.IsNullOrWhiteSpace(entry.Signer) ? null : entry.Signer.Trim(),
            string.IsNullOrWhiteSpace(entry.Note) ? null : entry.Note.Trim())).ToArray(),
        options.Revoked.Select(entry => entry.Key!.Trim()).ToArray());

    public static string Digest(TrustedKeysConfig config)
    {
        var builder = new StringBuilder();
        foreach (var entry in config.Trusted.OrderBy(e => e.PublicKeyMlDsa65, StringComparer.Ordinal))
            builder.Append('T').Append(entry.PublicKeyMlDsa65).Append('\0').Append(entry.SignedByIdentifier).Append('\u0001');
        foreach (var key in config.Revoked.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
            builder.Append('R').Append(key).Append('\u0001');
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    public static IReadOnlyCollection<TrustedSigningKeyDto> ToListing(TrustedKeysConfig config)
    {
        var listing = new List<TrustedSigningKeyDto>();
        foreach (var entry in config.Trusted)
        {
            listing.Add(new TrustedSigningKeyDto(
                DeclaredId(entry.PublicKeyMlDsa65), entry.PublicKeyMlDsa65,
                PluginSigningKeyFingerprint.Compute(entry.PublicKeyMlDsa65), entry.SignedByIdentifier,
                null, null, entry.Note, true, Source: "config"));
        }

        foreach (var key in config.Revoked.Distinct(StringComparer.Ordinal))
        {
            listing.Add(new TrustedSigningKeyDto(
                DeclaredId(key), key, PluginSigningKeyFingerprint.Compute(key), null,
                null, null, null, false, Source: "config"));
        }

        return listing;
    }

    private static Guid DeclaredId(string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("trusted-key:" + key)).AsSpan(0, 16));

    private static Func<IServiceProvider, Action<TrustedKeysConfig>> Changed => services =>
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger($"Reeve.Managed.{FeatureKeys.TrustedKeys}");
        return config =>
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var digest = Digest(config);
                LogManagedTrustedKeysDeclared(logger, config.Trusted.Count, config.Revoked.Count, digest);
            }
        };
    };

    private static Func<IServiceProvider, Action> Applied => services =>
        () => services.GetRequiredService<ITrustedKeysRevalidationSignal>().KeysChanged();

    private static string? KeyProblem(string name, string? key, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            problems.Add($"{name} is required");
            return null;
        }

        if (PluginManifestSignatureValidator.ValidatePublicKey(key).Count > 0)
        {
            problems.Add($"{name} is not an ML-DSA-65 public key (2604 canonical base64 characters, 1952 bytes)");
            return null;
        }

        return key.Trim();
    }

    private static void TextProblem(string name, string? text, int max, List<string> problems)
    {
        if (text is null) return;
        if (text.Length > max) problems.Add($"{name} is longer than {max} characters");
        if (text.Any(char.IsControl)) problems.Add($"{name} contains control characters");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The managed trusted signing keys declare {TrustedCount} trusted and {RevokedCount} revoked keys (digest {Digest}).")]
    private static partial void LogManagedTrustedKeysDeclared(ILogger logger, int trustedCount, int revokedCount, string digest);
}

public sealed class ManagedTrustedKeysSource(IFeatureConfig<TrustedKeysConfig> feature) : ITrustedKeysSource
{
    public Task<TrustedKeysConfig> ReadAsync(CancellationToken cancellationToken = default) =>
        feature.TryGet() is { } config
            ? Task.FromResult(config)
            : Task.FromException<TrustedKeysConfig>(new TrustedKeysNotReadException());
}
