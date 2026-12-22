#pragma warning disable CS0618 // ISystemClock used for parity with ReeveApiFactory
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Api.IntegrationTests.BackendCluster;
using Reeve.Application.Authentication;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Notifications;
using Reeve.Plugins.Zigbee2Mqtt;

namespace Reeve.Api.IntegrationTests.MultiReplicaTotp;

public sealed class MultiReplicaTotpTestFixture : IAsyncLifetime, Reeve.Api.IntegrationTests.Bootstrap.IClusterTestServices
{
    private const string PostgresUser = "postgres";
    private const string PostgresPassword = "postgres";

    private readonly string databaseName = $"reeve_totp_{Guid.NewGuid():N}";
    private readonly string postgresContainerName = $"reeve-multi-pg-{Guid.NewGuid():N}";
    private readonly string redisContainerName = $"reeve-multi-redis-{Guid.NewGuid():N}";
    private readonly int postgresPort = GetFreeTcpPort();
    private readonly int redisPort = GetFreeTcpPort();

    private static string? CiPostgresHost => Environment.GetEnvironmentVariable("CI_POSTGRES_HOST");
    private static string? CiRedisHost => Environment.GetEnvironmentVariable("CI_REDIS_HOST");
    private static bool UseCiServices => CiPostgresHost is not null;

    public static string PostgresHost => CiPostgresHost ?? "127.0.0.1";
    public int PostgresPort => CiPostgresHost is null ? postgresPort : 5432;
    public static string RedisHost => CiRedisHost ?? "127.0.0.1";
    public int RedisPort => CiRedisHost is null ? redisPort : 6379;

    public string DatabaseName => databaseName;
    public string PostgresConnectionString => string.Format(
        CultureInfo.InvariantCulture,
        "Host={0};Port={1};Database={2};Username={3};Password={4};Include Error Detail=true",
        PostgresHost, PostgresPort, databaseName, PostgresUser, PostgresPassword);

    public string RedisConnectionString => $"{RedisHost}:{RedisPort}";

    private string PostgresAdminConnectionString => string.Format(
        CultureInfo.InvariantCulture,
        "Host={0};Port={1};Database=postgres;Username={2};Password={3};Include Error Detail=true;Command Timeout=120",
        PostgresHost, PostgresPort, PostgresUser, PostgresPassword);

    public async ValueTask InitializeAsync()
    {
        if (!UseCiServices)
        {
            await StartPostgresAsync();
            await StartRedisAsync();
        }
        else
        {
            await WaitForAsync(
                async () =>
                {
                    try
                    {
                        await using var connection = new NpgsqlConnection(PostgresAdminConnectionString);
                        await connection.OpenAsync();
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                },
                isReady => isReady,
                TimeSpan.FromSeconds(120),
                "PostgreSQL CI service did not become ready.");
        }

        NpgsqlConnection.ClearAllPools();
        await using (var connection = new NpgsqlConnection(PostgresAdminConnectionString))
        {
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE);", connection);
            await drop.ExecuteNonQueryAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\";", connection);
            await create.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!UseCiServices)
        {
            await StopContainerAsync(redisContainerName);
            await StopContainerAsync(postgresContainerName);
        }
    }

    private async Task StartPostgresAsync()
    {
        await RunDockerCommandAsync(
            "run", "-d", "--rm",
            "--shm-size", "1g",
            "--name", postgresContainerName,
            "-e", $"POSTGRES_USER={PostgresUser}",
            "-e", $"POSTGRES_PASSWORD={PostgresPassword}",
            "-p", $"{postgresPort}:5432",
            "timescale/timescaledb:2.32.3-pg18");

        await WaitForAsync(
            async () =>
            {
                try
                {
                    await using var connection = new NpgsqlConnection(PostgresAdminConnectionString);
                    await connection.OpenAsync();
                    return true;
                }
                catch
                {
                    return false;
                }
            },
            isReady => isReady,
            TimeSpan.FromSeconds(180),
            "PostgreSQL test container did not become ready.");
    }

    private async Task StartRedisAsync()
    {
        await RunDockerCommandAsync(
            "run", "-d", "--rm",
            "--name", redisContainerName,
            "-p", $"{redisPort}:6379",
            "redis:8.12.2-alpine",
            "redis-server",
            "--bind", "0.0.0.0",
            "--protected-mode", "no");

        await WaitForTcpPortAsync(redisPort, TimeSpan.FromSeconds(45), "Redis test container did not become ready.");
    }

    private static async Task WaitForTcpPortAsync(int port, TimeSpan timeout, string failureMessage)
    {
        await WaitForAsync(
            async () =>
            {
                try
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync("127.0.0.1", port);
                    return true;
                }
                catch
                {
                    return false;
                }
            },
            isReady => isReady,
            timeout,
            failureMessage);
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T>> action, Func<T, bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var startedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAt < timeout)
        {
            var result = await action();
            if (predicate(result))
            {
                return result;
            }
            await Task.Delay(500);
        }
        throw new TimeoutException(failureMessage);
    }

    private static async Task RunDockerCommandAsync(params string[] arguments)
    {
        var result = await RunProcessAsync("docker", arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Docker command failed: docker {string.Join(' ', arguments)}{Environment.NewLine}{result.StdErr}");
        }
    }

    private static async Task StopContainerAsync(string containerName)
    {
        await RunProcessAsync("docker", ["rm", "-f", "-v", containerName]);
    }

    private static async Task<ProcessResult> RunProcessAsync(string fileName, params string[] arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}

internal sealed class ExceptionCaptureFilter(TotpReplicaApiFactory factory) : Microsoft.AspNetCore.Mvc.Filters.IExceptionFilter
{
    public void OnException(Microsoft.AspNetCore.Mvc.Filters.ExceptionContext context)
    {
        factory.SetLastUnhandledException(context.Exception);
    }
}

public sealed class TotpReplicaApiFactory : WebApplicationFactory<Program>
{
    private readonly string postgresConnectionString;
    private readonly string redisConnectionString;
    private readonly ApiSilos silos = new();

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 4, 28, 10, 0, 0, TimeSpan.Zero));

    public Exception? LastUnhandledException { get; private set; }

    internal void SetLastUnhandledException(Exception exception) => LastUnhandledException = exception;

    private readonly Reeve.Infrastructure.Authentication.TotpSecretEncryptor? sharedEncryptor;

    private readonly Reeve.Infrastructure.Authentication.IOidcBackchannelClient? oidcBackchannelStub;

    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? GitHubHttpResponder { get; set; }

    public Dictionary<string, string?> Settings { get; } = new(StringComparer.Ordinal);

    public Action<IServiceCollection>? ConfigureReplicaServices { get; init; }

    public TotpReplicaApiFactory(MultiReplicaTotpTestFixture fixture)
        : this(fixture, sharedEncryptor: null)
    {
    }

    public TotpReplicaApiFactory(
        MultiReplicaTotpTestFixture fixture,
        Reeve.Infrastructure.Authentication.TotpSecretEncryptor? sharedEncryptor,
        Reeve.Infrastructure.Authentication.IOidcBackchannelClient? oidcBackchannelStub = null)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        postgresConnectionString = fixture.PostgresConnectionString;
        redisConnectionString = fixture.RedisConnectionString;
        this.sharedEncryptor = sharedEncryptor;
        this.oidcBackchannelStub = oidcBackchannelStub;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        silos.AddTo(builder);
        builder.UseSetting("Bootstrap:WatchdogEnabled", "false");
        builder.UseSetting("BootstrapAdmin:InitialPassword", "TestPassword123!");
        builder.UseSetting("Authentication:Jwt:SigningKey", "SuperSecretSigningKeyForIntegrationTestsAndItMustBeAtLeast32CharsLong");
        builder.UseSetting("Authentication:Oidc:StateSigningKey", "VerySecretStateSigningKeyForOidcFlowInIntegrationTestsAndItMustBeAtLeast32CharsLong");
        builder.UseSetting("ConnectionStrings:PrimaryDatabase", postgresConnectionString);
        builder.UseSetting("Redis:ConnectionString", redisConnectionString);
        builder.UseSetting("Cluster:Redis:AskAuthenticationKey", "IntegrationTestAskAuthenticationKeyAtLeast32BytesLong0123");
        builder.UseSetting("RateLimiting:KeyPrefix", $"it-replica-{Guid.NewGuid():N}");
        builder.UseSetting("OpenTelemetry:EnableRedisInstrumentation", "false");
        builder.UseSetting("DetailedErrors", "true");
        builder.UseSetting("Workflow:Engine:ReplicaId", $"it-replica-{Guid.NewGuid():N}");
        builder.UseSetting(
            Reeve.Infrastructure.BackendCluster.BackendClusterOptions.SiloPortSetting,
            HostedDefaultSilo.FreePortPair().Silo.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        if (oidcBackchannelStub is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOidcBackchannelClient>();
                services.AddSingleton(oidcBackchannelStub);
            });
        }

        builder.ConfigureAppConfiguration((context, config) =>
        {
            foreach (var source in config.Sources.OfType<Microsoft.Extensions.Configuration.FileConfigurationSource>())
            {
                source.ReloadOnChange = false;
            }
        });

        builder.ConfigureServices(services =>
        {
            services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o =>
            {
                o.Filters.Add(new ExceptionCaptureFilter(this));
            });
        });

        builder.ConfigureServices(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(Reeve.Api.Controllers.LogicalDevicesController).Assembly);

            services.Configure<Microsoft.Extensions.Hosting.HostOptions>(hostOptions =>
                hostOptions.BackgroundServiceExceptionBehavior =
                    Microsoft.Extensions.Hosting.BackgroundServiceExceptionBehavior.Ignore);

            if (sharedEncryptor is not null)
            {
                services.RemoveAll<TotpSecretEncryptor>();
                services.AddSingleton(sharedEncryptor);
            }

            services.RemoveAll<IDeviceRealtimeNotifier>();
            services.RemoveAll<ILogicalDeviceRealtimeNotifier>();
            services.RemoveAll<Application.Abstractions.ISystemClock>();

            services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
            services.AddSingleton<Reeve.Application.Devices.ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
            services.AddSingleton<Reeve.Application.Abstractions.ISystemClock>(Clock);

            services.RemoveAll<Microsoft.Extensions.Options.IConfigureOptions<AuthenticationOptions>>();
            services.RemoveAll<Microsoft.Extensions.Options.IPostConfigureOptions<AuthenticationOptions>>();

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                options.DefaultScheme = TestAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(Reeve.Contracts.SessionCookieDefaults.SchemeName, _ => { })
            .AddScheme<PatAuthenticationOptions, PatAuthenticationHandler>(Reeve.Contracts.PatAuthenticationDefaults.SchemeName, _ => { })
            .AddPolicyScheme(Reeve.Contracts.PatAuthenticationDefaults.CookieOrPatSchemeName, Reeve.Contracts.PatAuthenticationDefaults.CookieOrPatSchemeName, options =>
            {
                options.ForwardDefaultSelector = _ => Reeve.Contracts.SessionCookieDefaults.SchemeName;
            });

            services.AddSingleton<PluginRegistry>(sp =>
            {
                var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
                var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                {
                    [new Zigbee2MqttPluginFactory().PluginTypeId] = new Zigbee2MqttPluginFactory(),
                    [new NotificationsPluginFactory().PluginTypeId] = new NotificationsPluginFactory(),
                    [new FakeVirtualDevicesPluginFactory(httpClientFactory).PluginTypeId] = new FakeVirtualDevicesPluginFactory(httpClientFactory),
                };
                return new PluginRegistry(
                    factories,
                    new DiscoveryMatcherIndex([]));
            });

            services.AddHttpClient("github")
                .ConfigurePrimaryHttpMessageHandler(() => new GitHubResponderHandler(this));

            ConfigureReplicaServices?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        silos.AssertNoneDied();
    }

    private sealed class GitHubResponderHandler(TotpReplicaApiFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            factory.GitHubHttpResponder?.Invoke(request, cancellationToken)
            ?? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { RequestMessage = request });
    }

    public async Task<(Guid UserId, string UserName)> SeedTestUserWithPasswordAsync(string userName, Guid roleId, string password)
    {
        using var initScope = Services.CreateScope();
        var initializer = initScope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDatabaseInitializer>();
        await initializer.InitializeAsync();

        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        if (await dbContext.Users.AnyAsync(u => u.UserName == userName))
        {
            var existing = await dbContext.Users.SingleAsync(u => u.UserName == userName);
            return (existing.Id, existing.UserName);
        }

        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
        var passwordHasher = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.IPasswordHasher>();
        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        dbContext.UserRoles.Add(new UserRole(userId, roleId, clock.UtcNow));
        dbContext.LocalCredentials.Add(new LocalCredential(userId, passwordHasher.HashPassword(password), false, false, clock.UtcNow, null));
        await dbContext.SaveChangesAsync();
        return (userId, userName);
    }

    public async Task SeedDefaultPoolAsync()
    {
        using var scope = Services.CreateScope();
        await PoolSeeding.SeedDefaultPoolAsync(scope.ServiceProvider);
    }
}
