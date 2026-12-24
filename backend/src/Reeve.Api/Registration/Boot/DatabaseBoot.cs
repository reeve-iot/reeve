using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Startup;

namespace Reeve.Api.Registration.Boot;

internal static class DatabaseBoot
{
    public static Task PrepareAsync(WebApplication app, bool installsStore = true) =>
        BootLockGate.RunAsync(
            app.Services.GetRequiredService<ISessionLocks>(),
            "ReeveDbInitializer_Leader",
            () => CheckAndMigrateAsync(app.Services, installsStore),
            app.Services.GetRequiredService<ILogger<Program>>(),
            TimeProvider.System);

    private static async Task CheckAndMigrateAsync(IServiceProvider services, bool installsStore)
    {
        var store = services.GetRequiredService<OrleansStoreInstaller>();
        await store.CheckReachableAsync();
        await services.GetRequiredService<SchemaCheck>().EnsureMayMigrateAsync();
        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>().InitializeAsync();
        }

        if (installsStore)
        {
            await store.EnsureAsync();
        }
    }
}
