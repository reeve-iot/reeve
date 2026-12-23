namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class RejoinBar : IAsyncDisposable
{
    private readonly ClusterAcceptanceFactory factory;
    private readonly string name = $"rejoin_bar_{Guid.NewGuid():N}";

    private RejoinBar(ClusterAcceptanceFactory factory) => this.factory = factory;

    public static async Task<RejoinBar> RaiseAsync(ClusterAcceptanceFactory factory, IServiceProvider host)
    {
        var bar = new RejoinBar(factory);
        await AcceptanceSupport.ScalarAsync<object>(
            factory,
            $"""
            CREATE FUNCTION reeve_cluster.{bar.name}() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'The test keeps % out of the cluster.', NEW.replica_id; END $$;
            CREATE TRIGGER {bar.name} BEFORE INSERT ON reeve_cluster.member
            FOR EACH ROW WHEN (NEW.replica_id = '{FenceSteps.ReplicaIdOf(host)}') EXECUTE FUNCTION reeve_cluster.{bar.name}();
            """);
        return bar;
    }

    public async ValueTask DisposeAsync() =>
        await AcceptanceSupport.ScalarAsync<object>(factory, $"DROP FUNCTION IF EXISTS reeve_cluster.{name}() CASCADE");
}
