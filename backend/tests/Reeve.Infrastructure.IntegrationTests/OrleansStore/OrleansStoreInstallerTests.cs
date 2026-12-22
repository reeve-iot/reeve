using AwesomeAssertions;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.IntegrationTests.Startup;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Startup;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.OrleansStore;

[Collection("InfrastructureIntegration")]
public sealed class OrleansStoreInstallerTests : IAsyncLifetime
{
    private static readonly StoreVersion First = new("sha256:scripts+1");
    private static readonly StoreVersion Second = new("sha256:scripts+2");

    private readonly string databaseName = $"reeve_cluster_it_{Guid.NewGuid():N}";

    private string AdminConnectionString =>
        $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database=reeve;Username=reeve;Password=reeve;Pooling=false";

    private string StoreConnectionString => ConnectionStringOf(databaseName);

    private string ClusterConnectionString => OrleansDatabaseOptions.InSchema(StoreConnectionString);

    private static string ConnectionStringOf(string database) =>
        $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={database};Username=reeve;Password=reeve;Pooling=false";

    private readonly List<string> extraDatabases = [];

    private readonly List<string> extraRoles = [];

    public async ValueTask InitializeAsync()
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\" TEMPLATE template0", connection);
        await create.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        foreach (var database in extraDatabases.Append(databaseName))
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }

        foreach (var role in extraRoles)
        {
            await using var dropRole = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{role}\"", connection);
            await dropRole.ExecuteNonQueryAsync();
        }
    }

    private OrleansStoreInstaller Installer() => Installer(ClusterConnectionString);

    private OrleansStoreInstaller Installer(string clusterConnectionString) => new(
        Options.Create(new OrleansDatabaseOptions { ConnectionString = clusterConnectionString }),
        TestLiveBackends.Over(StoreConnectionString, clusterConnectionString),
        NullLogger<OrleansStoreInstaller>.Instance);

    private Task StartOtherReplicaAsync() =>
        TestLiveBackends.InsertSiloAsync(StoreConnectionString, "backend/1.0.0/replica-other");

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(StoreConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(StoreConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<bool> TableExistsAsync(string table) =>
        (bool)(await ScalarAsync($"SELECT to_regclass('{table}') IS NOT NULL"))!;

    private async Task CreateDatabaseAsync(string database)
    {
        extraDatabases.Add(database);
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\" TEMPLATE template0", connection);
        await create.ExecuteNonQueryAsync();
    }

    private static async Task RoundTripAsync(string clusterConnectionString)
    {
        await using var stores = new PoolClusterStores(
            Options.Create(new OrleansDatabaseOptions { ConnectionString = clusterConnectionString }), NullLoggerFactory.Instance);
        var scope = new PoolScope("garage");
        var table = await stores.MembershipAsync(scope);
        var silo = SiloAddress.New(IPAddress.Parse("10.20.30.1"), 11111, 1);
        var empty = await table.ReadAllOrEmptyAsync(CancellationToken.None);
        var entry = new MembershipEntry
        {
            SiloAddress = silo,
            Status = SiloStatus.Active,
            HostName = "garage-1",
            SiloName = "silo-1",
            RoleName = "pool",
            ProxyPort = 30000,
            StartTime = DateTime.UtcNow,
            IAmAliveTime = DateTime.UtcNow,
        };
        (await table.InsertRow(entry, empty.Version.Next())).Should().BeTrue();
        (await table.ReadAllAsync(CancellationToken.None)).Members.Should().ContainSingle()
            .Which.Item1.SiloAddress.Should().Be(silo);

        var states = new PoolGrainStates(stores);
        var key = GrainId.Create("pool", "one").ToString();
        (await states.WriteAsync(scope, new GrainStateWriteRequest("pool", key, [1, 2, 3], null), CancellationToken.None))
            .Should().BeOfType<GrainStateOutcome.Written>();
        (await states.ReadAsync(scope, new GrainStateKey("pool", key), CancellationToken.None)).State.Should().Equal(1, 2, 3);
        await stores.PurgeStorageAsync(scope, CancellationToken.None);
        (await states.ReadAsync(scope, new GrainStateKey("pool", key), CancellationToken.None)).State.Should().BeNull();
    }

    [Fact]
    public async Task An_empty_store_is_installed_with_the_membership_and_storage_tables()
    {
        var action = await Installer().EnsureAsync(First);

        action.Should().Be(new OrleansStoreAction.Install());
        (await TableExistsAsync("cluster.orleansmembershiptable")).Should().BeTrue();
        (await TableExistsAsync("cluster.orleansmembershipversiontable")).Should().BeTrue();
        (await TableExistsAsync("cluster.orleansstorage")).Should().BeTrue();
        (await TableExistsAsync("cluster.orleansreminderstable")).Should().BeTrue();
        (await TableExistsAsync("cluster.orleansquery")).Should().BeTrue();
        (await ScalarAsync("SELECT count(*) FROM cluster.orleansquery WHERE querykey = 'UpsertReminderRowKey'")).Should().Be(1L);
        (await ScalarAsync("SELECT version FROM cluster.reeve_cluster_store")).Should().Be(First.Value);
        (await ScalarAsync("SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public'"))
            .Should().Be(0L, "nothing of the store lands in the public schema");
    }

    [Fact]
    public async Task Without_a_database_of_its_own_the_store_installs_beside_the_application_tables_and_a_pool_round_trips()
    {
        await ExecuteAsync("CREATE TABLE public.application_orders (id int PRIMARY KEY); INSERT INTO public.application_orders VALUES (7)");

        var action = await Installer().EnsureAsync(First);

        action.Should().Be(new OrleansStoreAction.Install());
        (await ScalarAsync("SELECT id FROM public.application_orders")).Should().Be(7);
        (await TableExistsAsync("cluster.orleansmembershiptable")).Should().BeTrue();
        (await TableExistsAsync("public.orleansmembershiptable")).Should().BeFalse();
        await RoundTripAsync(ClusterConnectionString);
        (await ScalarAsync("SELECT count(*) FROM cluster.orleansmembershiptable")).Should().Be(1L);
    }

    [Fact]
    public async Task A_separate_database_gets_the_same_schema_and_the_application_database_is_untouched()
    {
        var storeDatabase = $"reeve_cluster_it_store_{Guid.NewGuid():N}";
        await CreateDatabaseAsync(storeDatabase);
        var storeConnection = OrleansDatabaseOptions.InSchema(ConnectionStringOf(storeDatabase));

        var action = await Installer(storeConnection).EnsureAsync(First);

        action.Should().Be(new OrleansStoreAction.Install());
        await RoundTripAsync(storeConnection);
        await using (var store = new NpgsqlConnection(ConnectionStringOf(storeDatabase)))
        {
            await store.OpenAsync();
            await using var count = new NpgsqlCommand("SELECT count(*) FROM cluster.orleansmembershiptable", store);
            (await count.ExecuteScalarAsync()).Should().Be(1L);
        }

        (await ScalarAsync("SELECT to_regnamespace('cluster') IS NULL")).Should().Be(true);
    }

    [Fact]
    public async Task A_reinstall_drops_only_the_cluster_schema()
    {
        await ExecuteAsync(
            "CREATE SCHEMA other; CREATE TABLE other.keep (id int); INSERT INTO other.keep VALUES (1); "
            + "CREATE TABLE public.keep (id int); INSERT INTO public.keep VALUES (2); "
            + "CREATE FUNCTION public.keep_fn() RETURNS int LANGUAGE sql AS 'SELECT 3'");
        await Installer().EnsureAsync(First);
        await ExecuteAsync("CREATE TABLE cluster.marker (id int)");

        var action = await Installer().EnsureAsync(Second);

        action.Should().Be(new OrleansStoreAction.Recreate());
        (await TableExistsAsync("cluster.marker")).Should().BeFalse("a recreated store starts empty");
        (await TableExistsAsync("cluster.orleansmembershiptable")).Should().BeTrue();
        (await ScalarAsync("SELECT id FROM other.keep")).Should().Be(1);
        (await ScalarAsync("SELECT id FROM public.keep")).Should().Be(2);
        (await ScalarAsync("SELECT public.keep_fn()")).Should().Be(3);
    }

    [Fact]
    public async Task A_schema_that_existed_before_the_first_install_is_dropped_and_installed_again_by_a_version_change()
    {
        await ExecuteAsync("CREATE SCHEMA cluster; CREATE TABLE cluster.leftover (id int)");

        var first = await Installer().EnsureAsync(First);
        await ExecuteAsync("CREATE TABLE cluster.marker (id int)");
        var second = await Installer().EnsureAsync(Second);

        first.Should().Be(new OrleansStoreAction.Install());
        second.Should().Be(new OrleansStoreAction.Recreate());
        (await TableExistsAsync("cluster.leftover")).Should().BeFalse();
        (await TableExistsAsync("cluster.marker")).Should().BeFalse();
        (await TableExistsAsync("cluster.orleansmembershiptable")).Should().BeTrue();
    }

    [Fact]
    public async Task A_role_with_create_on_the_database_installs_and_recreates_the_store()
    {
        var role = $"reeve_cluster_it_role_{Guid.NewGuid():N}";
        extraRoles.Add(role);
        await ExecuteAsync($"CREATE ROLE \"{role}\" LOGIN PASSWORD 'p'; GRANT CREATE ON DATABASE \"{databaseName}\" TO \"{role}\"");
        var connection = OrleansDatabaseOptions.InSchema(
            $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={databaseName};Username={role};Password=p;Pooling=false");

        var first = await Installer(connection).EnsureAsync(First);
        var second = await Installer(connection).EnsureAsync(Second);

        first.Should().Be(new OrleansStoreAction.Install());
        second.Should().Be(new OrleansStoreAction.Recreate());
        (await ScalarAsync("SELECT version FROM cluster.reeve_cluster_store")).Should().Be(Second.Value);
    }

    [Fact]
    public async Task A_connection_whose_search_path_is_not_the_cluster_schema_is_refused_naming_the_pooler()
    {
        var ensure = () => Installer(StoreConnectionString).EnsureAsync(First);

        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage("*search path*pooler*");
        (await TableExistsAsync("public.orleansquery")).Should().BeFalse();
    }

    [Fact]
    public async Task A_search_path_that_only_starts_with_the_cluster_schema_name_is_refused()
    {
        var connection = new NpgsqlConnectionStringBuilder(StoreConnectionString) { SearchPath = "clusterfoo" }.ConnectionString;

        var ensure = () => Installer(connection).EnsureAsync(First);

        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage("*clusterfoo*pooler*");
    }

    [Fact]
    public async Task A_role_that_cannot_create_the_schema_is_refused_in_plain_words()
    {
        var role = $"reeve_cluster_it_role_{Guid.NewGuid():N}";
        extraRoles.Add(role);
        await ExecuteAsync($"CREATE ROLE \"{role}\" LOGIN PASSWORD 'p'");
        var connection = OrleansDatabaseOptions.InSchema(
            $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={databaseName};Username={role};Password=p;Pooling=false");

        var ensure = () => Installer(connection).EnsureAsync(First);

        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot create the schema 'cluster'*GRANT CREATE ON DATABASE*");
    }

    [Fact]
    public async Task A_store_at_the_same_version_is_kept_untouched()
    {
        await Installer().EnsureAsync(First);
        await ExecuteAsync("CREATE TABLE cluster.marker (id int)");

        var action = await Installer().EnsureAsync(First);

        action.Should().Be(new OrleansStoreAction.Keep());
        (await TableExistsAsync("cluster.marker")).Should().BeTrue("a kept store is not dropped");
    }

    [Fact]
    public async Task A_store_at_a_different_version_is_dropped_and_installed_again()
    {
        await Installer().EnsureAsync(First);
        await ExecuteAsync("CREATE TABLE cluster.marker (id int)");

        var action = await Installer().EnsureAsync(Second);

        action.Should().Be(new OrleansStoreAction.Recreate());
        (await TableExistsAsync("cluster.marker")).Should().BeFalse("a recreated store starts empty");
        (await TableExistsAsync("cluster.orleansmembershiptable")).Should().BeTrue();
        (await ScalarAsync("SELECT count(*) FROM cluster.reeve_cluster_store")).Should().Be(1L);
        (await ScalarAsync("SELECT version FROM cluster.reeve_cluster_store")).Should().Be(Second.Value);
    }

    [Fact]
    public async Task A_store_of_an_earlier_revision_is_recreated_by_the_current_build_with_the_reminders_table()
    {
        await Installer().EnsureAsync(First);
        await ExecuteAsync("DROP TABLE cluster.orleansreminderstable");

        var action = await Installer().EnsureAsync(StoreVersion.Current);

        action.Should().Be(new OrleansStoreAction.Recreate());
        (await TableExistsAsync("cluster.orleansreminderstable")).Should().BeTrue();
        (await ScalarAsync("SELECT version FROM cluster.reeve_cluster_store")).Should().Be(StoreVersion.Current.Value);
    }

    [Fact]
    public async Task A_store_whose_version_still_names_the_package_is_kept_by_the_build_with_the_same_scripts()
    {
        await Installer().EnsureAsync(new StoreVersion("10.4.2+store.2"));
        await ExecuteAsync("CREATE TABLE cluster.marker (id int)");

        var action = await Installer().EnsureAsync();

        action.Should().Be(new OrleansStoreAction.Keep());
        (await TableExistsAsync("cluster.marker")).Should().BeTrue();
        await Installer().VerifyAsync();
    }

    [Fact]
    public async Task Concurrent_boots_against_an_empty_store_install_once()
    {
        var boots = Enumerable.Range(0, 4).Select(_ => Task.Run(() => Installer().EnsureAsync(First))).ToArray();

        var actions = await Task.WhenAll(boots);

        actions.Count(action => action is OrleansStoreAction.Install).Should().Be(1);
        actions.Count(action => action is OrleansStoreAction.Keep).Should().Be(3);
        (await ScalarAsync("SELECT count(*) FROM cluster.reeve_cluster_store")).Should().Be(1L);
    }

    [Fact]
    public async Task A_version_change_is_refused_while_other_replicas_are_live()
    {
        await Installer().EnsureAsync(First);
        await ExecuteAsync("CREATE TABLE cluster.marker (id int)");

        await StartOtherReplicaAsync();

        var ensure = () => Installer().EnsureAsync(Second);

        await ensure.Should().ThrowAsync<StartRefusedException>().WithMessage("*take the full stop*");
        (await TableExistsAsync("cluster.marker")).Should().BeTrue("a refused recreate drops nothing");
        (await ScalarAsync("SELECT version FROM cluster.reeve_cluster_store")).Should().Be(First.Value);
    }

    [Fact]
    public async Task A_store_at_the_same_version_is_kept_while_other_replicas_are_live()
    {
        await Installer().EnsureAsync(First);
        await StartOtherReplicaAsync();

        var action = await Installer().EnsureAsync(First);

        action.Should().Be(new OrleansStoreAction.Keep());
    }

    [Fact]
    public async Task Verifying_an_empty_store_is_refused()
    {
        var verify = () => Installer().VerifyAsync(First);

        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage("*none*");
    }

    [Fact]
    public async Task Verifying_a_store_at_another_version_is_refused()
    {
        await Installer().EnsureAsync(First);

        var verify = () => Installer().VerifyAsync(Second);

        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{First.Value}*{Second.Value}*");
    }

    [Fact]
    public async Task Verifying_an_installed_store_passes()
    {
        await Installer().EnsureAsync(First);

        var verify = () => Installer().VerifyAsync(First);

        await verify.Should().NotThrowAsync();
    }
}
