using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Seams;

public sealed class ReeveWorkflowEditorTransactionConnectionTests
{
    [Fact]
    public async Task A_pooled_workflow_context_that_borrowed_the_host_transaction_returns_every_connection_it_opens_afterwards()
    {
        var workflowConnections = new FakeConnections();
        await using var services = new ServiceCollection()
            .AddDbContextPool<WorkflowDbContext>(options => options.UseNpgsql("Host=unused").AddInterceptors(workflowConnections))
            .BuildServiceProvider();
        var hostConnection = new FakeConnection();
        await using var host = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(hostConnection).Options);

        for (var request = 1; request <= 3; request++)
        {
            await using (var scope = services.CreateAsyncScope())
            {
                var workflowDb = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
                await using (var outer = await host.Database.BeginTransactionAsync())
                {
                    var transaction = new ReeveWorkflowEditorTransaction(host, workflowDb, WorkflowContextForTests.CompanionsFor(host));
                    await using (var save = await transaction.BeginAsync())
                        await save.CommitAsync();

                    hostConnection.State.Should().Be(ConnectionState.Open, "the host's transaction still runs on its connection");
                    await outer.CommitAsync();
                }

                await workflowDb.Database.OpenConnectionAsync();
                await workflowDb.Database.CloseConnectionAsync();
                workflowConnections.Open.Should().BeEmpty(
                    "request {0}: a read after the save closes the connection it opened, so it goes back to the pool", request);
            }

            workflowConnections.Open.Should().BeEmpty("request {0} ended", request);
        }
    }

    private sealed class FakeConnections : DbConnectionInterceptor
    {
        private readonly List<FakeConnection> created = [];

        public IReadOnlyList<FakeConnection> Open => [.. created.Where(connection => connection.State != ConnectionState.Closed)];

        public override InterceptionResult<DbConnection> ConnectionCreating(
            ConnectionCreatingEventData eventData, InterceptionResult<DbConnection> result)
        {
            var connection = new FakeConnection();
            created.Add(connection);
            return InterceptionResult<DbConnection>.SuppressWithResult(connection);
        }
    }

    private sealed class FakeConnection : DbConnection
    {
        private ConnectionState state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = "Host=unused";

        public override string Database => "unused";

        public override string DataSource => "unused";

        public override string ServerVersion => "18.0";

        public override ConnectionState State => state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Open() => state = ConnectionState.Open;

        public override void Close() => state = ConnectionState.Closed;

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new FakeTransaction(this, isolationLevel);

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class FakeTransaction(DbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolationLevel;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }
}
