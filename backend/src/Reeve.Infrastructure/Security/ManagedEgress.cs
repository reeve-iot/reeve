using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

public sealed class ManagedEgressOptions
{
    public const string SectionName = "Egress";

    public List<ManagedEgressEntryOptions> Entries { get; set; } = [];
}

public sealed class ManagedEgressEntryOptions
{
    public string? Kind { get; set; }

    public string? Pattern { get; set; }

    public string? Note { get; set; }
}

public static class ManagedEgress
{
    public const int MaxPatternLength = 512;

    public const int MaxNoteLength = 1000;

    public static ManagedFeatureBinding<ManagedEgressOptions, EgressAllowlistSnapshot> Binding { get; } = new(
        ManagedEgressOptions.SectionName,
        Validate,
        Build,
        services => services.GetRequiredService<EgressAllowlistProvider>().Install,
        (section, _) => section.Get<ManagedEgressOptions>() ?? new ManagedEgressOptions());

    public static IReadOnlyList<string> Validate(ManagedEgressOptions options)
    {
        var problems = new List<string>();
        for (var index = 0; index < options.Entries.Count; index++)
        {
            var entry = options.Entries[index];
            if (!Enum.TryParse<EgressAllowlistEntryKind>(entry.Kind, ignoreCase: true, out var kind)
                || !Enum.IsDefined(kind))
            {
                problems.Add($"Entries:{index}:Kind must be Host, PrivateHost or IpAddress");
                continue;
            }

            var pattern = (entry.Pattern ?? string.Empty).Trim();
            if (pattern.Length > MaxPatternLength || !IsValidPattern(kind, pattern))
                problems.Add($"Entries:{index}:Pattern is not a valid {kind} pattern");
            if (entry.Note is { Length: > MaxNoteLength })
                problems.Add($"Entries:{index}:Note is longer than {MaxNoteLength} characters");
        }

        return problems;
    }

    public static EgressAllowlistSnapshot Build(ManagedEgressOptions options)
    {
        var seen = new HashSet<(EgressAllowlistEntryKind, string)>();
        var entries = new List<ConfiguredEgressEntry>();
        foreach (var entry in options.Entries)
        {
            var kind = Enum.Parse<EgressAllowlistEntryKind>(entry.Kind!, ignoreCase: true);
            var pattern = entry.Pattern!.Trim();
            if (!seen.Add((kind, pattern.ToLowerInvariant()))) continue;
            entries.Add(new ConfiguredEgressEntry(kind, pattern, string.IsNullOrWhiteSpace(entry.Note) ? null : entry.Note.Trim()));
        }

        return EgressAllowlistSnapshot.FromEntries(entries);
    }

    public static bool IsValidPattern(EgressAllowlistEntryKind kind, string pattern) => kind switch
    {
        EgressAllowlistEntryKind.IpAddress => IPAddress.TryParse(pattern, out _),
        EgressAllowlistEntryKind.Host or EgressAllowlistEntryKind.PrivateHost => SsrfHostPattern.TryParse(pattern) is not null,
        _ => false,
    };
}
