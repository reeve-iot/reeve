using Orleans;
using Orleans.Runtime;

namespace Reeve.PluginHost.Grains.PoolCluster;

public sealed record SuspectWire(string Silo, DateTime Time);

public sealed record MembershipEntryWire(
    string Silo,
    int Status,
    IReadOnlyList<SuspectWire>? SuspectTimes,
    int ProxyPort,
    string HostName,
    string SiloName,
    string? RoleName,
    int UpdateZone,
    int FaultZone,
    DateTime StartTime,
    DateTime IAmAliveTime)
{
    public static MembershipEntryWire From(MembershipEntry entry) => new(
        entry.SiloAddress.ToParsableString(),
        (int)entry.Status,
        entry.SuspectTimes?.Select(suspect => new SuspectWire(suspect.Item1.ToParsableString(), suspect.Item2)).ToList(),
        entry.ProxyPort,
        entry.HostName!,
        entry.SiloName!,
        entry.RoleName,
        entry.UpdateZone,
        entry.FaultZone,
        entry.StartTime,
        entry.IAmAliveTime);

    public MembershipEntry ToEntry() => new()
    {
        SiloAddress = MembershipWireParsing.Silo(Silo),
        Status = (SiloStatus)Status,
        SuspectTimes = SuspectTimes?.Select(suspect => Tuple.Create(MembershipWireParsing.Silo(suspect.Silo), suspect.Time)).ToList(),
        ProxyPort = ProxyPort,
        HostName = HostName,
        SiloName = SiloName,
        RoleName = RoleName,
        UpdateZone = UpdateZone,
        FaultZone = FaultZone,
        StartTime = StartTime,
        IAmAliveTime = IAmAliveTime,
    };
}

public sealed record TableVersionWire(int Version, string ETag)
{
    public static TableVersionWire From(TableVersion version) => new(version.Version, version.VersionEtag);

    public TableVersion ToVersion() => new(Version, ETag);
}

public sealed record MemberRowWire(MembershipEntryWire Entry, string ETag);

public sealed record MembershipDataWire(IReadOnlyList<MemberRowWire> Members, TableVersionWire Version)
{
    public static MembershipDataWire From(MembershipTableData data) => new(
        data.Members.Select(member => new MemberRowWire(MembershipEntryWire.From(member.Item1), member.Item2)).ToList(),
        TableVersionWire.From(data.Version));

    public MembershipTableData ToData() => new(
        Members.Select(member => Tuple.Create(member.Entry.ToEntry(), member.ETag)).ToList(),
        Version.ToVersion());
}

public sealed record InitializeMembershipRequest(bool TryInitTableVersion);

public sealed record SiloRequest(string Silo);

public sealed record IAmAliveRequest(string Silo, DateTime IAmAliveTime)
{
    public static IAmAliveRequest From(MembershipEntry entry) => new(entry.SiloAddress.ToParsableString(), entry.IAmAliveTime);

    public MembershipEntry ToEntry(DateTime receivedAt) => new()
    {
        SiloAddress = MembershipWireParsing.Silo(Silo),
        IAmAliveTime = receivedAt,
    };
}

public sealed record InsertRowRequest(MembershipEntryWire Entry, TableVersionWire Version);

public sealed record UpdateRowRequest(MembershipEntryWire Entry, string ETag, TableVersionWire Version);

public sealed record CleanupRequest(DateTimeOffset BeforeDate);

public sealed record RowWriteResult(bool Applied);

public static class MembershipWireParsing
{
    public static SiloAddress Silo(string text)
    {
        try
        {
            return SiloAddress.FromParsableString(text);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new PoolClusterWireException("The silo address is not a silo address.", exception);
        }
    }
}
