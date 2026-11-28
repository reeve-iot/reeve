namespace Reeve.Infrastructure.Configuration;

public sealed class DiscoveryOptions
{
    public const string SectionName = "Discovery";

    public int IntervalSeconds { get; set; } = 300;

    public int CandidateTtlMinutes { get; set; } = 60;

    public int InventoryTtlMinutes { get; set; } = 10080;

    public int MaxCandidates { get; set; } = 1000;

    public MdnsDiscoveryOptions Mdns { get; set; } = new();
}

public sealed class MdnsDiscoveryOptions
{
    public string[] ServiceTypes { get; set; } =
    [
        "_esphomelib._tcp.local",
        "_hap._tcp.local",
        "_googlecast._tcp.local",
        "_workstation._tcp.local"
    ];
}
