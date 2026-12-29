using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Live;

[Collection("InfrastructureIntegration")]
public sealed partial class WatchedTablesTests
{
    [Fact]
    public async Task Every_table_a_group_reads_is_watched_for_that_group()
    {
        var name = $"watched_tables_{Guid.NewGuid():N}";
        await using var database = await TestDbContextFactory.CreateAsync(name);
        await using var workloads = WorkloadsTestContext.For(database);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        using var statements = new Statements(database.Database.GetDbConnection().Database);
        await using var services = Groups(connectionString);
        await using var scope = services.CreateAsyncScope();
        DbContext[] contexts = [database, workloads, scope.ServiceProvider.GetRequiredService<WorkflowDbContext>()];
        var watches = contexts.Select(context => ConfigTables.For(context.Model)).ToList();

        using var all = new AssertionScope();
        foreach (var snapshot in services.GetServices<IConfigSnapshot>())
        {
            statements.Taken();
            await snapshot.ReloadAsync(CancellationToken.None);

            var read = statements.Taken().SelectMany(TablesOf).ToHashSet();
            read.Should().NotBeEmpty($"{snapshot.Group} reads the database");
            read.Where(table => !watches.Any(watch => watch.GroupsWrittenBy($"DELETE FROM {table}").Contains(snapshot.Group)))
                .Should().BeEmpty($"a write to a table that {snapshot.Group} reads has to be announced for it");
        }
    }

    private static ServiceProvider Groups(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PrimaryDatabase"] = connectionString })
            .Build());
        services.AddSingleton(new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider));
        services.AddSingleton(new OidcSettingsResolver(TestDbContextFactory.DataProtectionProvider, NullLogger.Instance, new KnownSecretRegistry()));
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<IManagedWorkloadSettings>(new ManagedWorkloadSettings(ProvidersManaged: false, OrchestratorManaged: false));
        services.AddSingleton(Substitute.For<IWorkloadOrchestratorSettingsRules>());
        services.AddSingleton<WorkloadSecretProtection>();
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString), optionsLifetime: ServiceLifetime.Singleton);
        services.AddSingleton(new WorkloadsStoreOptions());
        services.AddDbContext<WorkloadsDbContext>(options => options.UseNpgsql(connectionString));
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString))).AddPostgreSqlSchema();
        return services.AddConfigurationCore().AddConfigurationGroups().BuildServiceProvider();
    }

    private static IEnumerable<string> TablesOf(string sql) =>
        Reads().Matches(sql.Replace("\"", string.Empty)).Select(read => read.Groups["table"].Value);

    [GeneratedRegex(@"\b(?:from|join)\s+(?<table>[a-z_][\w.]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Reads();

    private sealed class Statements : IDisposable
    {
        private readonly ConcurrentQueue<string> texts = new();
        private readonly ActivityListener listener;

        public Statements(string database)
        {
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.TagObjects.Any(tag => Equals(tag.Value, database))
                        && activity.TagObjects.FirstOrDefault(tag => tag.Key is "db.query.text" or "db.statement").Value is string text)
                    {
                        texts.Enqueue(text);
                    }
                },
            };
            ActivitySource.AddActivityListener(listener);
        }

        public IReadOnlyList<string> Taken()
        {
            var taken = new List<string>();
            while (texts.TryDequeue(out var text))
            {
                taken.Add(text);
            }

            return taken;
        }

        public void Dispose() => listener.Dispose();
    }
}
