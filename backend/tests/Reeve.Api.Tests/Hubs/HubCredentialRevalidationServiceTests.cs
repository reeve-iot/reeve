using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Api.Hubs;
using Reeve.Application.Authentication;

namespace Reeve.Api.Tests.Hubs;

public sealed class HubCredentialRevalidationServiceTests
{
    private readonly CredentialConnectionRegistry registry = new();
    private readonly FakeHubCredentialStateSource source = new();
    private readonly CapturingLogger<HubCredentialRevalidationService> logger = new();
    private readonly List<string> closed = [];
    private readonly HubCredential session = new(Guid.NewGuid(), HubCredentialKind.Session, "session");
    private readonly HubCredential token = new(Guid.NewGuid(), HubCredentialKind.PersonalAccessToken, "token");

    [Fact]
    public async Task A_check_closes_every_socket_of_a_credential_that_is_no_longer_live_and_no_other()
    {
        Connect("first-tab", session);
        Connect("second-tab", session);
        Connect("app", token);
        source.Dead.Add(session);

        await RunAsync();

        closed.Should().BeEquivalentTo("first-tab", "second-tab");
    }

    [Fact]
    public async Task A_check_that_keeps_failing_closes_no_socket_and_the_next_one_that_succeeds_does()
    {
        Connect("tab", session);
        Connect("app", token);
        source.Dead.Add(session);
        source.Failure = new InvalidOperationException("authority unavailable");

        for (var round = 0; round < 5; round++) await RunAsync();

        closed.Should().BeEmpty();
        logger.Entries.Should().HaveCount(5);

        source.Failure = null;
        await RunAsync();

        closed.Should().Equal("tab");
    }

    [Fact]
    public async Task A_failed_check_logs_the_kind_of_failure_and_not_its_message()
    {
        Connect("tab", session);
        source.Failure = new InvalidOperationException("carries a secret");

        await RunAsync();

        logger.Entries.Should().ContainSingle().Which.Should().Contain(nameof(InvalidOperationException)).And.NotContain("secret");
    }

    private void Connect(string connectionId, HubCredential credential) =>
        registry.Add(connectionId, credential, () => closed.Add(connectionId));

    private Task RunAsync() => new HubCredentialRevalidationService(registry, source, logger).RunTickAsync();
}

internal sealed class FakeHubCredentialStateSource : IHubCredentialStateSource
{
    public HashSet<HubCredential> Dead { get; } = [];
    public Exception? Failure { get; set; }
    public int ReadCount { get; private set; }

    public Task<IReadOnlySet<HubCredential>> ReadLiveAsync(IReadOnlyCollection<HubCredential> credentials, CancellationToken cancellationToken)
    {
        ReadCount++;
        return Failure is { } failure
            ? Task.FromException<IReadOnlySet<HubCredential>>(failure)
            : Task.FromResult<IReadOnlySet<HubCredential>>(credentials.Except(Dead).ToHashSet());
    }
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Add(exception is null ? formatter(state, null) : $"{formatter(state, exception)} {exception}");
}
