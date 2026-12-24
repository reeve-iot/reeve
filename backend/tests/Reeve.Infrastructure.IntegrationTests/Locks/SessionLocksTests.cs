using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Locks;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Locks;

[Collection("InfrastructureIntegration")]
public sealed class SessionLocksTests
{
    private static SessionLocks Lock() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PrimaryDatabase"] =
                $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database=reeve;" +
                "Username=reeve;Password=reeve",
        })
        .Build());

    private static string NewName() => $"boot-lock-test-{Guid.NewGuid():N}";

    [Fact]
    public async Task A_second_session_is_refused_while_the_first_holds_the_lock()
    {
        var name = NewName();
        await using var first = await Lock().TryAcquireAsync(name);
        first.Should().NotBeNull();

        var second = await Lock().TryAcquireAsync(name);

        second.Should().BeNull("a boot step runs on one replica at a time");
    }

    [Fact]
    public async Task Disposing_the_handle_frees_the_lock_for_the_next_session()
    {
        var name = NewName();
        var first = await Lock().TryAcquireAsync(name);
        first.Should().NotBeNull();
        await first!.DisposeAsync();

        await using var next = await Lock().TryAcquireAsync(name);

        next.Should().NotBeNull("closing the dedicated connection ends the session that held the lock");
    }

    [Fact]
    public async Task A_cancelled_acquire_leaves_the_lock_free()
    {
        var name = NewName();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => Lock().TryAcquireAsync(name, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        await using var next = await Lock().TryAcquireAsync(name);
        next.Should().NotBeNull("a grant the server made before the cancel died with its connection");
    }
}
