using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.OrleansStore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.OrleansStore;

[Collection("InfrastructureIntegration")]
public sealed class OrleansStoreInstallerTests : IAsyncLifetime
{
    private static readonly StoreVersion First = new("10.4.2+store.1");
    private static readonly StoreVersion Second = new("10.4.2+store.2");

    private readonly string databaseName = $"reeve_orleans_it_{Guid.NewGuid():N}";

    private string AdminConnectionString =>
        $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database=reeve;Username=reeve;Password=reeve;Pooling=false";

    private string StoreConnectionString =>
        $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={databaseName};Username=reeve;Password=reeve;Pooling=false";

    public async ValueTask InitializeAsync()
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
        await create.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private OrleansStoreInstaller Installer() => new(
        Options.Create(new OrleansDatabaseOptions { ConnectionString = StoreConnectionString }),
        NullLogger<OrleansStoreInstaller>.Instance);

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

    [Fact]
    public async Task An_empty_store_is_installed_with_the_membership_and_storage_tables()
    {
        var action = await Installer().EnsureAsync(First);

        action.Should().Be(OrleansStoreAction.Install);
        (await TableExistsAsync("orleansmembershiptable")).Should().BeTrue();
        (await TableExistsAsync("orleansmembershipversiontable")).Should().BeTrue();
        (await TableExistsAsync("orleansstorage")).Should().BeTrue();
        (await TableExistsAsync("orleansquery")).Should().BeTrue();
        (await ScalarAsync("SELECT version FROM reeve_orleans_store")).Should().Be(First.Value);
    }

    [Fact]
    public async Task A_store_at_the_same_version_is_kept_untouched()
    {
        await Installer().EnsureAsync(First);
        await ExecuteAsync("CREATE TABLE marker (id int)");

        var action = await Installer().EnsureAsync(First);

        action.Should().Be(OrleansStoreAction.Keep);
        (await TableExistsAsync("marker")).Should().BeTrue("a kept store is not dropped");
    }

    [Fact]
    public async Task A_store_at_a_different_version_is_dropped_and_installed_again()
    {
        await Installer().EnsureAsync(First);
        await ExecuteAsync("CREATE TABLE marker (id int)");

        var action = await Installer().EnsureAsync(Second);

        action.Should().Be(OrleansStoreAction.Recreate);
        (await TableExistsAsync("marker")).Should().BeFalse("a recreated store starts empty");
        (await TableExistsAsync("orleansmembershiptable")).Should().BeTrue();
        (await ScalarAsync("SELECT count(*) FROM reeve_orleans_store")).Should().Be(1L);
        (await ScalarAsync("SELECT version FROM reeve_orleans_store")).Should().Be(Second.Value);
    }

    [Fact]
    public async Task Concurrent_boots_against_an_empty_store_install_once()
    {
        var boots = Enumerable.Range(0, 4).Select(_ => Task.Run(() => Installer().EnsureAsync(First))).ToArray();

        var actions = await Task.WhenAll(boots);

        actions.Count(action => action == OrleansStoreAction.Install).Should().Be(1);
        actions.Count(action => action == OrleansStoreAction.Keep).Should().Be(3);
        (await ScalarAsync("SELECT count(*) FROM reeve_orleans_store")).Should().Be(1L);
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
