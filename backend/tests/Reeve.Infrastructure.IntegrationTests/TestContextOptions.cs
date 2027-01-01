using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestContextOptions
{
    public static DbContextOptionsBuilder<ReeveDbContext> Plain(string? connectionString) =>
        new DbContextOptionsBuilder<ReeveDbContext>().WithApplicationServices().UseNpgsql(connectionString).UseTimescaleDb();

    public static DbContextOptionsBuilder<ReeveDbContext> Watched(string? connectionString, ChangeInterceptor interceptor) =>
        new DbContextOptionsBuilder<ReeveDbContext>()
            .WithApplicationServices()
            .AddChangeInterceptor(interceptor)
            .UseReeveDatabase(connectionString);

    public static DbContextOptionsBuilder<ReeveDbContext> Watched(string? connectionString, IServiceProvider services) =>
        Watched(connectionString, services.GetRequiredService<ChangeInterceptor>());

    public static DbContextOptionsBuilder<ReeveDbContext> Watched(string? connectionString, IChangeChannel changes) =>
        Watched(connectionString, new ChangeInterceptor(() => changes, NullLogger<ChangeInterceptor>.Instance));
}
