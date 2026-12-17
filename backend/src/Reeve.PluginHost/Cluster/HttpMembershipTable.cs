using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.PluginHost.Cluster;

public sealed class HttpMembershipTable(PoolBackendClient backend) : IMembershipTable
{
    private static readonly PoolClusterJson Json = PoolClusterJson.Default;

    public Task InitializeMembershipTable(bool tryInitTableVersion) =>
        InitializeMembershipTableAsync(tryInitTableVersion, CancellationToken.None);

    public Task InitializeMembershipTableAsync(bool tryInitTableVersion, CancellationToken cancellationToken) =>
        backend.PostAsync(PoolClusterRoutes.MembershipInitialize, new InitializeMembershipRequest(tryInitTableVersion), Json.InitializeMembershipRequest, cancellationToken);

    public Task DeleteMembershipTableEntries(string clusterId) => DeleteMembershipTableEntriesAsync(clusterId, CancellationToken.None);

    public Task DeleteMembershipTableEntriesAsync(string clusterId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("A pool cannot delete its cluster: only the backend, when it deletes the pool, removes a cluster's rows.");

    public Task CleanupDefunctSiloEntries(DateTimeOffset beforeDate) =>
        CleanupDefunctSiloEntriesAsync(beforeDate, CancellationToken.None);

    public Task CleanupDefunctSiloEntriesAsync(DateTimeOffset beforeDate, CancellationToken cancellationToken) =>
        backend.PostAsync(PoolClusterRoutes.MembershipCleanup, new CleanupRequest(beforeDate), Json.CleanupRequest, cancellationToken);

    public Task<MembershipTableData> ReadRow(SiloAddress key) => ReadRowAsync(key, CancellationToken.None);

    public async Task<MembershipTableData> ReadRowAsync(SiloAddress key, CancellationToken cancellationToken)
    {
        var reply = await backend.PostAsync(PoolClusterRoutes.MembershipReadRow, new SiloRequest(key.ToParsableString()), Json.SiloRequest, cancellationToken).ConfigureAwait(false);
        return reply.Read(Json.MembershipDataWire).ToData();
    }

    public Task<MembershipTableData> ReadAll() => ReadAllAsync(CancellationToken.None);

    public async Task<MembershipTableData> ReadAllAsync(CancellationToken cancellationToken)
    {
        var reply = await backend.PostAsync(PoolClusterRoutes.MembershipReadAll, cancellationToken).ConfigureAwait(false);
        return reply.Read(Json.MembershipDataWire).ToData();
    }

    public Task<bool> InsertRow(MembershipEntry entry, TableVersion tableVersion) =>
        InsertRowAsync(entry, tableVersion, CancellationToken.None);

    public async Task<bool> InsertRowAsync(MembershipEntry entry, TableVersion tableVersion, CancellationToken cancellationToken)
    {
        var request = new InsertRowRequest(MembershipEntryWire.From(entry), TableVersionWire.From(tableVersion));
        var reply = await backend.PostAsync(PoolClusterRoutes.MembershipInsert, request, Json.InsertRowRequest, cancellationToken).ConfigureAwait(false);
        return reply.Read(Json.RowWriteResult).Applied;
    }

    public Task<bool> UpdateRow(MembershipEntry entry, string etag, TableVersion tableVersion) =>
        UpdateRowAsync(entry, etag, tableVersion, CancellationToken.None);

    public async Task<bool> UpdateRowAsync(MembershipEntry entry, string etag, TableVersion tableVersion, CancellationToken cancellationToken)
    {
        var request = new UpdateRowRequest(MembershipEntryWire.From(entry), etag, TableVersionWire.From(tableVersion));
        var reply = await backend.PostAsync(PoolClusterRoutes.MembershipUpdate, request, Json.UpdateRowRequest, cancellationToken).ConfigureAwait(false);
        return reply.Read(Json.RowWriteResult).Applied;
    }

    public Task UpdateIAmAlive(MembershipEntry entry) => UpdateIAmAliveAsync(entry, CancellationToken.None);

    public Task UpdateIAmAliveAsync(MembershipEntry entry, CancellationToken cancellationToken) =>
        backend.PostAsync(PoolClusterRoutes.MembershipIAmAlive, MembershipEntryWire.From(entry), Json.MembershipEntryWire, cancellationToken);
}
