using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperGrainResetInterceptorTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    private ServiceProvider services = null!;
    private FakeLiveHelperValues values = null!;
    private Guid user;

    public async ValueTask InitializeAsync()
    {
        var databaseName = "helper-grain-reset-" + Guid.NewGuid().ToString("n")[..12];
        await using var seed = TestDbContextFactory.Create(databaseName);
        user = Guid.NewGuid();
        await seed.SeedUserAsync(user);
        var connectionString = seed.Database.GetConnectionString()!;
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options
                .UseNpgsql(connectionString)
                .UseTimescaleDb()
                .AddInterceptors(new HelperGrainResetInterceptor(
                    () => values, NullLogger<HelperGrainResetInterceptor>.Instance)))
            .BuildServiceProvider();
        values = new FakeLiveHelperValues(services.GetRequiredService<IServiceScopeFactory>());
    }

    public async ValueTask DisposeAsync() => await services.DisposeAsync();

    [Fact]
    public async Task A_changed_config_resets_the_grain_after_the_commit()
    {
        var id = await SeedAsync();
        await using var database = Open();
        await using var transaction = await database.Database.BeginTransactionAsync();
        var helper = await database.Helpers.SingleAsync(row => row.Id == id);
        database.Entry(helper).Property(row => row.ConfigJson).CurrentValue = """{"max":5}""";
        await database.SaveChangesAsync();
        values.Resets.Should().BeEmpty("the change is not committed yet");

        await transaction.CommitAsync();

        values.Resets.Should().ContainSingle().Which.Should().Equal(id);
    }

    [Fact]
    public async Task A_rolled_back_change_resets_nothing()
    {
        var id = await SeedAsync();
        await using var database = Open();
        await using (var transaction = await database.Database.BeginTransactionAsync())
        {
            database.Helpers.Remove(await database.Helpers.SingleAsync(row => row.Id == id));
            await database.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        values.Resets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_value_alone_resets_nothing()
    {
        var id = await SeedAsync();
        await using var database = Open();
        (await database.Helpers.SingleAsync(row => row.Id == id)).SetValue("2", Now);

        await database.SaveChangesAsync();

        values.Resets.Should().BeEmpty();
    }

    [Fact]
    public async Task Removing_a_device_resets_the_grain_of_its_helper()
    {
        var device = new LogicalDevice(
            Guid.NewGuid(), "Switch", "Lamp", null, new DeviceSource(Guid.NewGuid(), "src-lamp", "Switch", null, Now), Now);
        await using (var seed = Open())
        {
            seed.LogicalDevices.Add(device);
            await seed.SaveChangesAsync();
        }

        var id = await SeedAsync(device.Id);
        await using var database = Open();

        await LogicalDeviceRemoval.RemoveAsync(
            database, await database.LogicalDevices.SingleAsync(row => row.Id == device.Id), CancellationToken.None);
        await database.SaveChangesAsync();

        values.Resets.Should().ContainSingle().Which.Should().Equal(id);
    }

    private ReeveDbContext Open() =>
        services.CreateScope().ServiceProvider.GetRequiredService<ReeveDbContext>();

    private async Task<Guid> SeedAsync(Guid? device = null)
    {
        var id = Guid.NewGuid();
        await using var database = Open();
        database.Helpers.Add(new Helper(id, HelperType.Counter, $"h{id:N}", "Helper", "1", "{}", device, user, Now));
        await database.SaveChangesAsync();
        return id;
    }
}
