using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperGrainResetTests : IAsyncLifetime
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
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddSingleton(TimeProvider.System);
        registrations.AddSingleton<IClusterBus>(new FakeClusterBus());
        registrations.AddSingleton<IChangeChannel, ChangeChannel>();
        registrations.AddChangeWatch();
        registrations.AddSingleton<IWriterChangeFollower>(_ => new HelperGrainResetFollower(() => values));
        registrations.AddDbContext<ReeveDbContext>((provider, options) => options
            .UseReeveDatabase(connectionString)
            .AddInterceptors(provider.GetServices<IInterceptor>()));
        services = registrations.BuildServiceProvider();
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
        var helper = await database.Helpers.SingleAsync(row => row.Id == id);
        database.Entry(helper).Property(row => row.ValueJson).CurrentValue = "2";

        await database.SaveChangesAsync();

        values.Resets.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_with_the_same_config_written_differently_resets_nothing()
    {
        var id = await SeedAsync(configJson: """{"min":0,"max":10}""");
        var helpers = Service();

        await helpers.UpdateAsync(
            id, new HelperUpdateInput("Renamed", """{ "max": 10,   "min": 0 }"""), CancellationToken.None);
        values.Resets.Should().BeEmpty();

        await helpers.UpdateAsync(id, new HelperUpdateInput("Renamed", """{"min":0,"max":11}"""), CancellationToken.None);

        values.Resets.Should().ContainSingle().Which.Should().Equal(id);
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
            database, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), await database.LogicalDevices.SingleAsync(row => row.Id == device.Id), CancellationToken.None);
        await database.SaveChangesAsync();

        values.Resets.Should().ContainSingle().Which.Should().Equal(id);
    }

    private HelperService Service()
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var clock = new TestClock(Now);
        return new HelperService(
            scopes,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            clock,
            Options.Create(new HelpersOptions { MaxHelpers = 500 }),
            ExpressionDependencyWalker.Instance,
            new NoOpHelperEvaluationRequests(),
            new HelperTypedTreeCache(),
            HelperContexts.Builder(scopes, clock, HomeConfigs.Default),
            values,
            HelperContexts.Devices(scopes),
            HelperContexts.Helpers(scopes), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
    }

    private ReeveDbContext Open() =>
        services.CreateScope().ServiceProvider.GetRequiredService<ReeveDbContext>();

    private async Task<Guid> SeedAsync(Guid? device = null, string configJson = "{}")
    {
        var id = Guid.NewGuid();
        await using var database = Open();
        database.Helpers.Add(new Helper(id, HelperType.Counter, $"h{id:N}", "Helper", "1", configJson, device, user, Now));
        await database.SaveChangesAsync();
        return id;
    }
}
