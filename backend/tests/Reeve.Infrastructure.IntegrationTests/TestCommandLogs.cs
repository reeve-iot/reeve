using System.Runtime.CompilerServices;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestCommandLogs
{
    private static readonly ConditionalWeakTable<ReeveDbContext, CommandLogWriter> Writers = [];

    public static CommandLogWriter For(ReeveDbContext database) => Writers.GetValue(database, static source =>
    {
        var connectionString = source.Database.GetConnectionString();
        return Over(() => new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).UseTimescaleDb().Options);
    });

    public static void Use(ReeveDbContext database, CommandLogWriter writer) => Writers.AddOrUpdate(database, writer);

    public static CommandLogWriter Over(Func<DbContextOptions<ReeveDbContext>> options) => new(
        new CommandLogStore(new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(options()))
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>()),
        new FakeTimeProvider(),
        NullLogger<CommandLogWriter>.Instance);

    public static Task FlushCommandLogAsync(this ReeveDbContext database) => For(database).FlushAsync(CancellationToken.None);
}
