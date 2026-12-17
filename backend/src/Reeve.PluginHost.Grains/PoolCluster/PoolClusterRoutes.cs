namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolClusterRoutes
{
    public const string Prefix = "/api/pool-cluster";

    public const string MembershipInitialize = Prefix + "/membership/initialize";
    public const string MembershipDeleteAll = Prefix + "/membership/delete-all";
    public const string MembershipCleanup = Prefix + "/membership/cleanup";
    public const string MembershipReadRow = Prefix + "/membership/read-row";
    public const string MembershipReadAll = Prefix + "/membership/read-all";
    public const string MembershipInsert = Prefix + "/membership/insert";
    public const string MembershipUpdate = Prefix + "/membership/update";
    public const string MembershipIAmAlive = Prefix + "/membership/i-am-alive";

    public const string StorageRead = Prefix + "/storage/read";
    public const string StorageWrite = Prefix + "/storage/write";
    public const string StorageClear = Prefix + "/storage/clear";

    public const string Certificate = Prefix + "/certificate";
}
