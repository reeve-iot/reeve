using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

internal sealed record StoredState(
    string? TypedJson = null,
    string? RawJson = null,
    DateTimeOffset? ObservedAtUtc = null,
    long Version = 1,
    string? DescriptorJson = null);

internal sealed record StoredRow(
    string? TypedJson,
    string? RawJson,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset? ObservedAtUtc,
    long Version,
    string? DescriptorJson);

internal static class DeviceRows
{
    public static readonly DateTimeOffset Start = new(2026, 5, 4, 10, 0, 0, TimeSpan.Zero);

    public static string Typed(double temperature, DateTimeOffset updatedAt) =>
        JsonSerializer.Serialize(new { currentTemperature = temperature, online = true, lastUpdateUtc = updatedAt });

    public static double TemperatureOf(string typedJson)
    {
        using var document = JsonDocument.Parse(typedJson);
        return document.RootElement.GetProperty("currentTemperature").GetDouble();
    }

    public static string Pooled(string connectionString) =>
        PrimaryConnectionString.Bound(
            new ConfigurationBuilder().Build(),
            new NpgsqlConnectionStringBuilder(connectionString) { Pooling = true }.ConnectionString).ConnectionString;

    public static void AddDatabase(IServiceCollection services, string connectionString, params IInterceptor[] interceptors) =>
        services.AddDbContext<ReeveDbContext>(options =>
            options.UseNpgsql(connectionString).UseTimescaleDb().AddInterceptors(interceptors));

    public static void AddDeviceServices(IServiceCollection services, string connectionString, params IInterceptor[] interceptors)
    {
        AddDatabase(services, connectionString, interceptors);
        services.AddDeviceStateWriter();
        services.AddCommandLogWriter();
        if (services.All(service => service.ServiceType != typeof(IMachineRunStore)))
        {
            services.AddDbContext<WorkflowDbContext>(options =>
                options.UseNpgsql(connectionString).UseWorkflowPostgreSqlSchema().AddInterceptors(interceptors));
            AddRunStore(services);
        }
    }

    public static void AddRunStore(IServiceCollection services)
    {
        services.AddSingleton<IMachineRunStore>(provider => new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>()));
        services.AddBackendSiloService<IMachineRunStore>();
    }

    public static void AddDeviceWaits(
        IServiceCollection services, string connectionString, Func<ILiveDeviceStates, ILiveDeviceStates>? wrap = null)
    {
        AddDeviceServices(services, Pooled(connectionString));
        services.AddSingleton<ILiveDeviceStates>(provider =>
        {
            var states = new GrainDeviceStates(
                provider.GetRequiredService<IBackendCluster>(), provider.GetRequiredService<DeviceStateWriter>(),
                provider.GetRequiredService<BackendReplicas>(), provider.GetRequiredService<IHostApplicationLifetime>());
            return wrap?.Invoke(states) ?? states;
        });
        services.AddSingleton(provider =>
        {
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            return new DeviceIngestViewCache(
                async (id, cancellationToken) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    return await DeviceIngestView.LoadAsync(
                        scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), id, cancellationToken);
                },
                Substitute.For<ISystemClock>(),
                new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
                new DeviceIngestViewPending(),
                new FakeDeviceView());
        });
    }

    public static async Task<Guid[]> AddDeviceAsync(string connectionString, Guid deviceId, params StoredState?[] sources)
    {
        await using var database = Context(connectionString);
        var created = sources.Select(_ => NewSource()).ToArray();
        var device = new LogicalDevice(deviceId, "Light", "Hall light", null, created[0], Start);
        foreach (var source in created.Skip(1))
        {
            device.AttachSource(source, Start);
        }

        database.LogicalDevices.Add(device);
        await database.SaveChangesAsync();
        for (var index = 0; index < sources.Length; index++)
        {
            if (sources[index] is { } state)
            {
                await StoreAsync(connectionString, created[index].Id, state);
            }
        }

        return [.. created.Select(source => source.Id)];
    }

    public static async Task<Guid> AddSourceAsync(string connectionString, Guid deviceId, StoredState? state = null)
    {
        await using var database = Context(connectionString);
        var device = await database.LogicalDevices.Include(found => found.Sources).SingleAsync(found => found.Id == deviceId);
        var source = NewSource();
        device.AttachSource(source, Start);
        database.DeviceSources.Add(source);
        await database.SaveChangesAsync();
        if (state is not null)
        {
            await StoreAsync(connectionString, source.Id, state);
        }

        return source.Id;
    }

    public static async Task<StoredRow?> ReadAsync(string connectionString, Guid sourceId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT typed_state_json::text, raw_payload_json::text, captured_at_utc, source_observed_at_utc, state_version,
                   capability_descriptor_json::text
            FROM core.device_current_states JOIN core.device_last_reports USING (device_source_id)
            WHERE device_source_id = @source
            """,
            connection);
        command.Parameters.AddWithValue("source", sourceId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new StoredRow(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetFieldValue<DateTimeOffset>(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static async Task StoreAsync(string connectionString, Guid sourceId, StoredState state)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO core.device_current_states
                (device_source_id, raw_payload_json, typed_state_json, capability_descriptor_json)
            VALUES (@source, @raw::jsonb, @typed::jsonb, @descriptor::jsonb);
            INSERT INTO core.device_last_reports
                (device_source_id, captured_at_utc, last_seen_at_utc, source_observed_at_utc, state_version)
            VALUES (@source, @captured, @captured, @observed, @version)
            """,
            connection);
        command.Parameters.AddWithValue("source", sourceId);
        command.Parameters.AddWithValue("raw", (object?)state.RawJson ?? DBNull.Value);
        command.Parameters.AddWithValue("typed", (object?)state.TypedJson ?? DBNull.Value);
        command.Parameters.AddWithValue("captured", Start);
        command.Parameters.AddWithValue("observed", (object?)state.ObservedAtUtc ?? DBNull.Value);
        command.Parameters.AddWithValue("version", state.Version);
        command.Parameters.AddWithValue("descriptor", (object?)state.DescriptorJson ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public static async Task MoveSourceAsync(string connectionString, Guid sourceId, Guid toDevice)
    {
        await using var database = Context(connectionString);
        await database.DeviceSources.Where(source => source.Id == sourceId)
            .ExecuteUpdateAsync(set => set.SetProperty(source => source.LogicalDeviceId, toDevice));
    }

    private static DeviceSource NewSource() => new(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "Light", null, Start);

    private static ReeveDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).UseTimescaleDb().Options);
}

internal sealed class WatchedTime : FakeTimeProvider
{
    private int armed;

    public WatchedTime()
        : base(DeviceRows.Start)
    {
    }

    public bool Armed => Volatile.Read(ref armed) > 0;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var watched = new WatchedTimer(this);
        watched.Inner = base.CreateTimer(
            held =>
            {
                watched.Disarmed();
                callback(held);
            },
            state,
            dueTime,
            period);
        watched.Track(dueTime);
        return watched;
    }

    private sealed class WatchedTimer(WatchedTime time) : ITimer
    {
        private int counted;

        public ITimer Inner { get; set; } = null!;

        public void Track(TimeSpan dueTime)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                Disarmed();
            }
            else if (Interlocked.Exchange(ref counted, 1) == 0)
            {
                Interlocked.Increment(ref time.armed);
            }
        }

        public void Disarmed()
        {
            if (Interlocked.Exchange(ref counted, 0) == 1)
            {
                Interlocked.Decrement(ref time.armed);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Track(dueTime);
            return Inner.Change(dueTime, period);
        }

        public void Dispose()
        {
            Disarmed();
            Inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Disarmed();
            return Inner.DisposeAsync();
        }
    }
}

internal sealed class StateWrites : DbCommandInterceptor
{
    private int writes;
    private int valueWrites;
    private int commands;
    private TaskCompletionSource? held;
    private TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Writes => Volatile.Read(ref writes);

    public int ValueWrites => Volatile.Read(ref valueWrites);

    public int Commands => Volatile.Read(ref commands);

    public bool Fail { get; set; }

    public int FailAfter { get; set; } = int.MaxValue;

    public Task Reached => reached.Task;

    public void Hold()
    {
        reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release()
    {
        var released = held;
        held = null;
        released?.TrySetResult();
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref commands);
        var storesValues = command.CommandText.Contains("INSERT INTO core.device_current_states", StringComparison.Ordinal);
        if (storesValues || command.CommandText.Contains("UPDATE core.device_last_reports", StringComparison.Ordinal))
        {
            if (held is { } gate)
            {
                reached.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (Fail || Writes >= FailAfter)
            {
                throw new InvalidOperationException("the database is away");
            }

            Interlocked.Increment(ref writes);
            if (storesValues)
            {
                Interlocked.Increment(ref valueWrites);
            }
        }

        return result;
    }
}

internal sealed class LogBook : ILoggerFactory
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> entries = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries => [.. entries];

    public int Count(LogLevel level, string fragment) =>
        entries.Count(entry => entry.Level == level && entry.Message.Contains(fragment, StringComparison.Ordinal));

    public ILogger CreateLogger(string categoryName) => new Category(entries);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Category(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
