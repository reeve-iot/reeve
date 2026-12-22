using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class LoginAttemptGateTests
{
    private const int MaxAttempts = 3;
    private static readonly IPAddress Attacker = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress Household = IPAddress.Parse("198.51.100.20");

    private readonly TestClock clock = new(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingLogger logger = new();

    private LoginAttemptGate Gate(bool enabled = true) => new(
        clock,
        Options.Create(new LoginLockoutOptions { MaxAttempts = MaxAttempts, DurationSeconds = 900, Enabled = enabled }),
        logger);

    private static async Task FailAsync(LoginAttemptGate gate, IPAddress address, int times)
    {
        for (var i = 0; i < times; i++)
        {
            (await gate.BeginAsync(address)).Blocked.Should().BeFalse();
        }
    }

    [Fact]
    public async Task MaxAttempts_failures_block_the_address_until_the_window_ends()
    {
        var gate = Gate();
        await FailAsync(gate, Attacker, MaxAttempts);

        var blocked = await gate.BeginAsync(Attacker);

        blocked.Blocked.Should().BeTrue();
        blocked.RetryAfter.Should().Be(TimeSpan.FromSeconds(900));
        clock.UtcNow = clock.UtcNow.AddSeconds(900);
        (await gate.BeginAsync(Attacker)).Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task A_blocked_address_does_not_block_another_one()
    {
        var gate = Gate();
        await FailAsync(gate, Attacker, MaxAttempts);

        (await gate.BeginAsync(Household)).Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task Wrong_codes_and_wrong_passwords_are_counted_apart()
    {
        var gate = Gate();
        var user = Guid.NewGuid();
        for (var i = 0; i < MaxAttempts; i++)
        {
            (await gate.BeginTotpAsync(user)).Blocked.Should().BeFalse();
        }

        (await gate.BeginTotpAsync(user)).Blocked.Should().BeTrue();
        (await gate.BeginTotpAsync(Guid.NewGuid())).Blocked.Should().BeFalse();
        (await gate.BeginAsync(Attacker)).Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task A_return_after_the_window_ended_takes_nothing_from_the_next_one_below_zero()
    {
        var gate = Gate();
        var attempt = await gate.BeginAsync(Attacker);
        clock.UtcNow = clock.UtcNow.AddSeconds(900);

        await gate.ReturnAsync(attempt);

        await FailAsync(gate, Attacker, MaxAttempts);
        (await gate.BeginAsync(Attacker)).Blocked.Should().BeTrue();
    }

    [Fact]
    public async Task A_full_gate_forgets_the_oldest_address()
    {
        var gate = Gate();
        await FailAsync(gate, Attacker, MaxAttempts);
        for (var i = 0; i < LoginAttemptGate.MaxTrackedSubjects; i++)
        {
            await gate.BeginTotpAsync(Guid.NewGuid());
        }

        (await gate.BeginAsync(Attacker)).Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task Returned_attempts_never_block()
    {
        var gate = Gate();
        for (var i = 0; i < MaxAttempts * 2; i++)
        {
            var attempt = await gate.BeginAsync(Household);
            attempt.Blocked.Should().BeFalse();
            await gate.ReturnAsync(attempt);
        }
    }

    [Fact]
    public async Task A_success_does_not_wipe_the_failures_before_it()
    {
        var gate = Gate();
        await FailAsync(gate, Attacker, MaxAttempts - 1);
        await gate.ReturnAsync(await gate.BeginAsync(Attacker));
        await FailAsync(gate, Attacker, 1);

        (await gate.BeginAsync(Attacker)).Blocked.Should().BeTrue();
    }

    [Fact]
    public async Task A_block_names_the_counted_address_once_per_window()
    {
        var gate = Gate();
        await FailAsync(gate, Attacker, MaxAttempts);

        for (var i = 0; i < 3; i++)
        {
            (await gate.BeginAsync(Attacker)).Blocked.Should().BeTrue();
        }

        logger.Messages.Should().ContainSingle().Which.Should().Contain(Attacker.ToString());
    }

    [Fact]
    public async Task A_disabled_gate_never_blocks()
    {
        var gate = Gate(enabled: false);
        await FailAsync(gate, Attacker, MaxAttempts * 2);
    }

    private sealed class RecordingLogger : ILogger<LoginAttemptGate>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
