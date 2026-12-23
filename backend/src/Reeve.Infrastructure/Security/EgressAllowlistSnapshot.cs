using System.Net;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

public sealed record EgressRow(Guid Id, EgressAllowlistEntryKind Kind, string Pattern);

public sealed record ConfiguredEgressEntry(EgressAllowlistEntryKind Kind, string Pattern, string? Note);

public sealed record EgressAllowlistSnapshot(
    IReadOnlyList<SsrfHostPattern> AllowedHostPatterns,
    IReadOnlyList<SsrfHostPattern> AllowedPrivateHostPatterns,
    IReadOnlySet<IPAddress> AllowedAddresses)
{
    public static EgressAllowlistSnapshot Empty { get; } = new([], [], new HashSet<IPAddress>());

    public IReadOnlyList<ConfiguredEgressEntry> ConfiguredEntries { get; init; } = [];

    public bool RestrictsHosts { get; init; } = AllowedHostPatterns.Count > 0;

    public static EgressAllowlistSnapshot Build(IReadOnlyList<EgressRow> enabledRows, ILogger logger)
    {
        var hosts = new List<SsrfHostPattern>();
        var privateHosts = new List<SsrfHostPattern>();
        var addresses = new HashSet<IPAddress>();
        var hostRows = 0;
        foreach (var row in enabledRows)
        {
            switch (row.Kind)
            {
                case EgressAllowlistEntryKind.Host:
                    hostRows++;
                    if (SsrfHostPattern.TryParse(row.Pattern, logger) is { } host) hosts.Add(host);
                    break;
                case EgressAllowlistEntryKind.PrivateHost:
                    if (SsrfHostPattern.TryParse(row.Pattern, logger) is { } privateHost) privateHosts.Add(privateHost);
                    break;
                case EgressAllowlistEntryKind.IpAddress:
                    if (IPAddress.TryParse(row.Pattern, out var ip)) addresses.Add(EgressAddresses.Normalize(ip));
                    else logger.LogWarning("[EgressAllowlist] Skipping malformed IpAddress entry '{Pattern}' (id {Id}).", row.Pattern, row.Id);
                    break;
            }
        }
        return new EgressAllowlistSnapshot(hosts, privateHosts, addresses) { RestrictsHosts = hostRows > 0 };
    }

    public static EgressAllowlistSnapshot FromEntries(IReadOnlyList<ConfiguredEgressEntry> entries)
    {
        var hosts = new List<SsrfHostPattern>();
        var privateHosts = new List<SsrfHostPattern>();
        var addresses = new HashSet<IPAddress>();
        foreach (var entry in entries)
        {
            switch (entry.Kind)
            {
                case EgressAllowlistEntryKind.Host:
                    hosts.Add(SsrfHostPattern.TryParse(entry.Pattern) ?? throw new ArgumentException("A host pattern is not valid.", nameof(entries)));
                    break;
                case EgressAllowlistEntryKind.PrivateHost:
                    privateHosts.Add(SsrfHostPattern.TryParse(entry.Pattern) ?? throw new ArgumentException("A host pattern is not valid.", nameof(entries)));
                    break;
                case EgressAllowlistEntryKind.IpAddress:
                    addresses.Add(EgressAddresses.Normalize(IPAddress.Parse(entry.Pattern)));
                    break;
            }
        }
        return new EgressAllowlistSnapshot(hosts, privateHosts, addresses) { ConfiguredEntries = entries };
    }
}
