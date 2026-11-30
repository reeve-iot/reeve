using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class PostgresJsonFunctionTranslationTests
{
    private static readonly Guid DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static (ReeveDbContext Db, CapturedCommands Captured) Context()
    {
        var captured = new CapturedCommands();
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=unused")
            .AddInterceptors(captured)
            .Options);
        return (db, captured);
    }

    [Fact]
    public async Task Stripping_the_carried_keys_is_one_update_run_by_the_database()
    {
        var (db, captured) = Context();
        await using var _ = db;

        await RehomeCarry.StripAsync(db, DeviceId, DateTimeOffset.UnixEpoch, new ModelChangeEntries(), CancellationToken.None);

        var sql = captured.Single();
        sql.Should().StartWith("UPDATE integration.device_cloud_exposure");
        sql.Should().NotContain("SELECT");
    }

    [Fact]
    public async Task Deleting_an_empty_exposure_is_one_delete()
    {
        var (db, captured) = Context();
        await using var _ = db;

        await RehomeCarry.DeleteEmptyAsync(db, DeviceId, new ModelChangeEntries(), CancellationToken.None);

        captured.Single().Should().StartWith("DELETE FROM integration.device_cloud_exposure");
    }

    [Fact]
    public async Task Forgetting_a_sink_edits_and_filters_the_runtime_setting_in_one_update()
    {
        var (db, captured) = Context();
        await using var _ = db;

        await AlertDeliverySinks.ForgetAsync(db, Guid.Parse("22222222-2222-2222-2222-222222222222"), DateTimeOffset.UnixEpoch, CancellationToken.None);

        var sql = captured.Single();
        sql.Should().StartWith("UPDATE core.runtime_settings").And.NotContain("SELECT");
    }

    [Fact]
    public void The_gate_state_read_selects_the_jsonb_type_of_the_active_backend_value()
    {
        var (db, _) = Context();
        using var _ = db;

        var sql = db.RuntimeSettings.Where(row => row.Category == "object_storage" && row.Key == "active_backend")
            .Select(row => PostgresJsonFunctions.JsonbTypeof(row.Value)).ToQueryString();

        sql.Should().Contain("jsonb_typeof(").And.Contain("runtime_settings");
    }

    [Fact]
    public async Task Reading_a_member_as_text_renders_jsonb_object_field_text()
    {
        var (db, captured) = Context();
        await using var _ = db;

        await db.RuntimeSettings.Where(row => PostgresJsonFunctions.JsonbObjectFieldText(row.Value, "a") == "b").ExecuteDeleteAsync();

        captured.Single().Should().Contain("jsonb_object_field_text(");
    }

    private sealed class CapturedCommands : DbConnectionInterceptor, IDbCommandInterceptor
    {
        private readonly List<string> _texts = [];

        public string Single() => _texts.Should().ContainSingle().Subject;

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            InterceptionResult.Suppress();

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            new(InterceptionResult.Suppress());

        public ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _texts.Add(command.CommandText);
            return new(InterceptionResult<int>.SuppressWithResult(0));
        }

        public InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            _texts.Add(command.CommandText);
            return InterceptionResult<int>.SuppressWithResult(0);
        }
    }
}
