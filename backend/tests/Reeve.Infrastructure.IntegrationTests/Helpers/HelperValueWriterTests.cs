using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperValueWriterTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    private readonly IHelperGrain grain = Substitute.For<IHelperGrain>();
    private ServiceProvider services = null!;
    private HelperValueWriter writer = null!;
    private Guid user;
    private string databaseName = null!;

    public async ValueTask InitializeAsync()
    {
        databaseName = "helper-value-writer-" + Guid.NewGuid().ToString("n")[..12];
        await using var seed = TestDbContextFactory.Create(databaseName);
        user = Guid.NewGuid();
        await seed.SeedUserAsync(user);
        var connectionString = seed.Database.GetConnectionString()!;
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString).UseTimescaleDb())
            .BuildServiceProvider();
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.GetGrain<IHelperGrain>(Arg.Any<Guid>()).Returns(grain);
        writer = new HelperValueWriter(
            services.GetRequiredService<IServiceScopeFactory>(), cluster, new FakeTimeProvider(Now),
            NullLogger<HelperValueWriter>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        writer.Dispose();
        await services.DisposeAsync();
    }

    [Fact]
    public async Task A_row_of_the_stored_type_with_a_newer_version_is_written()
    {
        var id = await SeedAsync(HelperType.Number, "1");

        await StoreAsync(Row(id, HelperType.Number, "2", version: 5) with
        {
            Status = HelperEvaluationStatus.EvaluationError,
            Detail = "broken",
            StatusChangedAtUtc = Now,
        });

        var stored = await StoredAsync(id);
        (stored.ValueJson, stored.ValueVersion).Should().Be(("2", 5L));
        stored.LastEvaluationStatus.Should().Be(HelperEvaluationStatus.EvaluationError);
        stored.LastEvaluationDetail.Should().Be("broken");
        stored.LastEvaluationStatusChangedAtUtc.Should().Be(Now);
        await grain.DidNotReceive().RefusedAsync(Arg.Any<long>());
    }

    [Fact]
    public async Task A_row_of_another_type_is_refused_and_its_grain_told()
    {
        var id = await SeedAsync(HelperType.Number, "1");

        await StoreAsync(Row(id, HelperType.Counter, "2", version: 5));

        (await StoredAsync(id)).ValueJson.Should().Be("1");
        await grain.Received(1).RefusedAsync(5);
    }

    [Fact]
    public async Task A_row_of_another_result_type_is_refused()
    {
        var id = await SeedAsync(HelperType.ExpressionDerived, "1", "Number");

        await StoreAsync(Row(id, HelperType.ExpressionDerived, "2", version: 5) with { ResultType = "Int" });

        (await StoredAsync(id)).ValueJson.Should().Be("1");
        await grain.Received(1).RefusedAsync(5);
    }

    [Fact]
    public async Task A_row_of_a_lower_version_than_the_stored_one_is_refused()
    {
        var id = await SeedAsync(HelperType.Number, "1");
        await StoreAsync(Row(id, HelperType.Number, "2", version: 5));

        await using (var database = Open())
        {
            await database.Helpers.Where(helper => helper.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(helper => helper.ValueVersion, 10L));
        }

        await StoreAsync(Row(id, HelperType.Number, "3", version: 6));

        (await StoredAsync(id)).ValueJson.Should().Be("2");
        await grain.Received(1).RefusedAsync(6);
    }

    [Fact]
    public async Task The_same_row_stored_twice_reads_as_written_the_second_time()
    {
        var id = await SeedAsync(HelperType.Number, "1");
        var row = Row(id, HelperType.Number, "2", version: 5);
        await StoreAsync(row);

        await StoreAsync(row);

        (await StoredAsync(id)).ValueJson.Should().Be("2");
        await grain.DidNotReceive().RefusedAsync(Arg.Any<long>());
    }

    [Fact]
    public async Task The_grain_of_a_removed_helper_is_told()
    {
        await StoreAsync(Row(Guid.NewGuid(), HelperType.Number, "2", version: 5));

        await grain.Received(1).RefusedAsync(5);
    }

    [Fact]
    public async Task The_time_of_the_stored_helper_is_not_moved_back()
    {
        var id = await SeedAsync(HelperType.Number, "1");

        await StoreAsync(Row(id, HelperType.Number, "2", version: 5) with { UpdatedAtUtc = Now.AddHours(-1) });

        var stored = await StoredAsync(id);
        stored.ValueJson.Should().Be("2");
        stored.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task The_rows_are_locked_in_the_order_of_their_ids()
    {
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        var (lower, higher) = (ids.Min(), ids.Max());
        await SeedAsync(HelperType.Number, "1", id: higher);
        await SeedAsync(HelperType.Number, "1", id: lower);

        await using var holder = Open();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM automation.helpers WHERE "Id" = {lower} FOR NO KEY UPDATE""");
        writer.Offer(Row(higher, HelperType.Number, "2", version: 5), changed: true);
        writer.Offer(Row(lower, HelperType.Number, "2", version: 5), changed: true);
        var stored = writer.FlushAsync(CancellationToken.None);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(databaseName, stored);

        await holder.ArrangeByHandAsync(() => holder.Database.ExecuteSqlAsync(
            $"""UPDATE automation.helpers SET "DisplayName" = 'Held' WHERE "Id" = {higher}"""));
        await transaction.CommitAsync();
        await stored;

        (await StoredAsync(lower)).ValueJson.Should().Be("2");
        (await StoredAsync(higher)).ValueJson.Should().Be("2");
    }

    private static HelperValueRow Row(Guid id, HelperType type, string valueJson, long version) =>
        new(id, "helper", type, null, version, valueJson, Now, HelperEvaluationStatus.Unknown, null, null);

    private Task StoreAsync(HelperValueRow row)
    {
        writer.Offer(row, changed: true);
        return writer.FlushAsync(CancellationToken.None);
    }

    private ReeveDbContext Open() =>
        services.CreateScope().ServiceProvider.GetRequiredService<ReeveDbContext>();

    private async Task<Helper> StoredAsync(Guid id)
    {
        await using var database = Open();
        return await database.Helpers.AsNoTracking().SingleAsync(helper => helper.Id == id);
    }

    private async Task<Guid> SeedAsync(HelperType type, string valueJson, string? resultType = null, Guid? id = null)
    {
        var helperId = id ?? Guid.NewGuid();
        await using var database = Open();
        database.Helpers.Add(new Helper(
            helperId, type, $"h{helperId:N}", "Helper", valueJson, "{}", null, user, Now, resultType: resultType));
        await database.SaveChangesAsync();
        return helperId;
    }
}
