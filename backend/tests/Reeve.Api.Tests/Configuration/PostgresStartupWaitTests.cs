using System.Net.Sockets;
using System.Security.Authentication;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Reeve.Api.Configuration;
using Reeve.Application.Bootstrap;

namespace Reeve.Api.Tests.Configuration;

public sealed class PostgresStartupWaitTests
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider time = new();
    private readonly StringWriter log = new();

    private static NpgsqlException Refused() =>
        new("Failed to connect to 127.0.0.1:5432", new SocketException((int)SocketError.ConnectionRefused));

    private static PostgresException ServerError(string sqlState) =>
        new("server answered", "FATAL", "FATAL", sqlState);

    private Task RunAsync(TimeSpan wait, Func<int, Exception?> outcomeOfAttempt, Action<int>? onAttempt = null)
    {
        var attempt = 0;
        return PostgresStartupWait.WaitAsync(
            _ =>
            {
                attempt++;
                onAttempt?.Invoke(attempt);
                var failure = outcomeOfAttempt(attempt);
                if (failure is null)
                {
                    return Task.CompletedTask;
                }
                time.Advance(ConnectTimeout);
                return Task.FromException(failure);
            },
            (delay, _) =>
            {
                time.Advance(delay);
                return Task.CompletedTask;
            },
            wait,
            log,
            time,
            CancellationToken.None);
    }

    [Fact]
    public async Task A_database_that_answers_inside_the_window_ends_the_wait_without_a_failure()
    {
        var attempts = 0;

        await RunAsync(TimeSpan.FromSeconds(30), attempt => attempt < 4 ? Refused() : null, attempt => attempts = attempt);

        attempts.Should().Be(4);
        log.ToString().Should().Contain("Retrying").And.Contain("answered after 4 attempt(s)");
    }

    [Fact]
    public async Task A_database_still_unreachable_past_the_window_fails_with_the_last_reason()
    {
        var attempts = 0;
        var started = time.GetUtcNow();

        var wait = () => RunAsync(TimeSpan.FromSeconds(10), _ => Refused(), attempt => attempts = attempt);

        (await wait.Should().ThrowAsync<PostgresStartupWaitExpiredException>())
            .Which.Message.Should().Contain("Database:StartupWaitSeconds").And.Contain("127.0.0.1:5432");
        (time.GetUtcNow() - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(10), "the window is waited out");
        attempts.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task A_zero_wait_tries_once()
    {
        var attempts = 0;

        var wait = () => RunAsync(TimeSpan.Zero, _ => Refused(), attempt => attempts = attempt);

        await wait.Should().ThrowAsync<PostgresStartupWaitExpiredException>();
        attempts.Should().Be(1);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.CannotConnectNow)]
    [InlineData(PostgresErrorCodes.AdminShutdown)]
    [InlineData(PostgresErrorCodes.ProtocolViolation)]
    [InlineData(PostgresErrorCodes.ConnectionFailure)]
    public async Task A_transient_server_answer_is_waited_for(string sqlState)
    {
        var attempts = 0;

        await RunAsync(
            TimeSpan.FromSeconds(30),
            attempt => attempt == 1 ? ServerError(sqlState) : null,
            attempt => attempts = attempt);

        attempts.Should().Be(2);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.InvalidPassword)]
    [InlineData(PostgresErrorCodes.InvalidCatalogName)]
    [InlineData(PostgresErrorCodes.UndefinedTable)]
    public async Task A_server_that_answers_with_an_error_ends_the_wait_at_once(string sqlState)
    {
        var attempts = 0;

        await RunAsync(TimeSpan.FromSeconds(30), _ => ServerError(sqlState), attempt => attempts = attempt);

        attempts.Should().Be(1, "the database steps report a server's answer, and they count it when it can be recorded");
        log.ToString().Should().NotContain("Retrying");
    }

    public static TheoryData<Exception> ClientSideRefusals => new()
    {
        new NpgsqlException("No password has been provided but the backend requires one (in SASL/SCRAM-SHA-256)"),
        new NpgsqlException("Exception while performing SSL handshake", new AuthenticationException("remote certificate")),
    };

    [Theory]
    [MemberData(nameof(ClientSideRefusals))]
    public async Task A_client_side_refusal_ends_the_wait_at_once(Exception refusal)
    {
        var attempts = 0;

        await RunAsync(TimeSpan.FromSeconds(30), _ => refusal, attempt => attempts = attempt);

        attempts.Should().Be(1, "retrying cannot supply a missing password or fix a TLS setting");
    }

    [Fact]
    public async Task An_error_after_a_retry_is_reported_as_an_answer()
    {
        await RunAsync(
            TimeSpan.FromSeconds(30),
            attempt => attempt == 1 ? Refused() : ServerError(PostgresErrorCodes.InvalidPassword),
            null);

        log.ToString().Should().Contain("answered after 2 attempt(s), with an error");
    }

    [Theory]
    [InlineData(null, 90)]
    [InlineData("0", 0)]
    [InlineData("600", 600)]
    public void The_wait_is_read_from_its_own_key(string? value, int expectedSeconds)
    {
        PostgresStartupWait.ReadWait(Configuration(("Database:StartupWaitSeconds", value)))
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Theory]
    [InlineData("ninety")]
    [InlineData("601")]
    [InlineData("-1")]
    public void A_wait_outside_its_range_is_refused_with_the_key_named(string value)
    {
        var read = () => PostgresStartupWait.ReadWait(Configuration(("Database:StartupWaitSeconds", value)));

        read.Should().Throw<InvalidOperationException>().WithMessage("*Database:StartupWaitSeconds*");
    }

    [Fact]
    public void A_bad_value_elsewhere_in_the_database_section_does_not_stop_the_wait()
    {
        PostgresStartupWait.ReadWait(Configuration(("Database:CommandTimeoutSeconds", "thirty")))
            .Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task A_boot_state_the_database_cannot_serve_reads_fresh_and_records_nothing()
    {
        var configuration = Configuration(
            ("REPLICA_ID", "replica-a"),
            ("ConnectionStrings:PrimaryDatabase", "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1"));

        (await SafeModeBootstrap.ReadBootStateAtStartupAsync(configuration)).Should().Be(BootState.Fresh);
        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "InvalidOperationException: boom")).Should().BeNull();
        (await SafeModeBootstrap.RecordSuccessfulBootAsync(configuration)).Should().BeFalse();
        (await SafeModeBootstrap.RecordRefusalAsync(configuration, "refused")).Should().BeFalse();
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            entries.Select(entry => new KeyValuePair<string, string?>(entry.Key, entry.Value))).Build();
}
