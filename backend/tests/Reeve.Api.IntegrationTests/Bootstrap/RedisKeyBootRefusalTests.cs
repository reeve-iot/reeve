using AwesomeAssertions;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class RedisKeyBootRefusalTests : IAsyncLifetime
{
    private readonly MultiReplicaTotpTestFixture fixture = new();

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task A_serving_host_without_a_redis_key_fails_its_start_and_names_the_key(string? connectionString)
    {
        var environment = ChildHostEnvironment.Serving(fixture, $"it-{Guid.NewGuid():N}", "00:00:30", out _);
        environment["Redis__ConnectionString"] = connectionString ?? string.Empty;

        using var host = ChildHost.Start(environment, []);

        (await host.WaitForExitAsync(TimeSpan.FromMinutes(2))).Should().Be(75, host.Log);
        host.Errors.Should().ContainSingle(line => line.StartsWith("[start] ", StringComparison.Ordinal), host.Log)
            .Which.Should().Contain("Redis:ConnectionString");
    }
}
