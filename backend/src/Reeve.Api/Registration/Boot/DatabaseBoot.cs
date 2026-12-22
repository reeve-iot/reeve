using Microsoft.Extensions.Options;
using Reeve.Api.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.HostWindow;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Startup;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Api.Registration.Boot;

internal static class DatabaseBoot
{
    public static async Task InitializeDatabasesAsync(WebApplication host, OrleansStoreMode orleansMode = OrleansStoreMode.Install)
    {
        var orleansStore = host.Services.GetRequiredService<OrleansStoreInstaller>();
        await orleansStore.CheckReachableAsync();
        await StartupWindow.RunAsync(
            host.Services.GetRequiredService<IHostWindowCheck>(),
            async () => await host.Services.GetRequiredService<IClusterMigrationRunner>().MigrateAsync(),
            async () =>
            {
                using var scope = host.Services.CreateScope();
                var initializer = scope.ServiceProvider.GetRequiredService<ReeveDatabaseInitializer>();
                await initializer.InitializeAsync();
            });
        Task orleansStep = orleansMode switch
        {
            OrleansStoreMode.Install => EnsureStoreAsync(orleansStore),
            OrleansStoreMode.Verify => orleansStore.VerifyAsync(),
            OrleansStoreMode.Skip => Task.CompletedTask,
            _ => throw new ArgumentOutOfRangeException(nameof(orleansMode), orleansMode, null),
        };
        await orleansStep;
    }

    private static async Task EnsureStoreAsync(OrleansStoreInstaller store)
    {
        try
        {
            await store.EnsureAsync();
        }
        catch (StartRefusedException refusal)
        {
            throw new HostWindowRefusedException(refusal.Message);
        }
    }

    public static async Task StartAsync(WebApplication app)
    {
        await StartupOptionsValidation.ValidateThenAsync(app.Services, async () =>
        {
            var databaseStartupOptions = app.Services.GetRequiredService<IOptions<DatabaseStartupOptions>>().Value;
            if (databaseStartupOptions.RunMigrationsOnStartup)
            {
                await BootLockGate.RunAsync(
                    app.Services.GetRequiredService<IBootLockProvider>(),
                    "ReeveDbInitializer_Leader",
                    () => InitializeDatabasesAsync(app),
                    app.Services.GetRequiredService<ILogger<Program>>(),
                    TimeProvider.System);
            }
            else
            {
                await StartupWindow.RunAsync(app.Services.GetRequiredService<IHostWindowCheck>(), null, null);

                await app.Services.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.VerifyOnly);
                await app.Services.GetRequiredService<OrleansStoreInstaller>().VerifyAsync();
            }
        });
    }

    public static async Task FailBootAsync(Exception ex, IConfiguration config, BootstrapOptions options)
    {
        if (ManagedBootRefusal.Find(ex) is { } managedRefusal)
        {
            ManagedBootRefusal.Refuse(managedRefusal, Console.Error, ManagedBootRefusal.ExitsProcess(options.WatchdogEnabled), Environment.Exit);
        }

        Console.Error.WriteLine($"[safe-mode] Top-level boot failure: {ex.GetType().Name}: {ex.Message}");
        try
        {
            var failures = await SafeModeBootstrap.RecordBootFailureAsync(config, $"{ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine(failures is { } recorded
                ? $"[safe-mode] Boot failure {recorded} recorded for this replica."
                : "[safe-mode] Boot failure not counted toward safe mode.");
        }
        catch (Exception persistEx)
        {
            Console.Error.WriteLine($"[safe-mode] Failed to persist boot-failure state: {persistEx.Message}");
        }
        if (!options.WatchdogEnabled)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
        }
        Environment.Exit(75);
    }

    public static async Task RefuseBootAsync(HostWindowRefusedException refusal, IConfiguration config, BootstrapOptions options, bool record)
    {
        Console.Error.WriteLine($"[window] Refusing to start: {refusal.Message}");
        if (record)
        {
            try
            {
                Console.Error.WriteLine(await SafeModeBootstrap.RecordRefusalAsync(config, refusal.Message)
                    ? "[window] Refusal recorded for this replica."
                    : "[window] Refusal not recorded.");
            }
            catch (Exception persistEx)
            {
                Console.Error.WriteLine($"[window] Failed to persist the refusal: {persistEx.Message}");
            }
        }

        if (!options.WatchdogEnabled && System.Reflection.Assembly.GetEntryAssembly() != typeof(Program).Assembly)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
        }

        Environment.Exit(HostWindowRefusedException.ExitCode);
    }
}
