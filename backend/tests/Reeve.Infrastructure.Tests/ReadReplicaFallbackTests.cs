using System.Reflection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests;

public sealed class ReadReplicaFallbackTests
{
    private const string NeverOpened = "Host=localhost;Database=reeve;Username=u;Password=p";

    private static readonly FieldInfo ContextField =
        typeof(DeviceTelemetryHourlyQueries).GetField("dbContext", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("Expected a private 'dbContext' field on DeviceTelemetryHourlyQueries.");

    private static ReeveDbContext Primary() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(NeverOpened).Options);

    private static ReeveReadDbContext Replica() =>
        new(new DbContextOptionsBuilder<ReeveReadDbContext>().UseNpgsql(NeverOpened).Options);

    [Fact]
    public void Queries_use_the_read_context_when_one_is_supplied()
    {
        using var primary = Primary();
        using var replica = Replica();

        var queries = new DeviceTelemetryHourlyQueries(primary, replica);

        ContextField.GetValue(queries).Should().BeSameAs(replica);
    }

    [Fact]
    public void Queries_fall_back_to_the_primary_context_without_a_read_context()
    {
        using var primary = Primary();

        var queries = new DeviceTelemetryHourlyQueries(primary);

        ContextField.GetValue(queries).Should().BeSameAs(primary);
    }
}
