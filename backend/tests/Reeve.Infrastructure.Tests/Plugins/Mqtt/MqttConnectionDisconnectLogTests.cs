using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionDisconnectLogTests
{

    [Fact]
    public async Task A_dropped_connection_logs_the_reason_the_broker_gave()
    {
        var logger = new CapturingLogger();
        var client = Substitute.For<IMqttClient>();
        Func<MqttClientDisconnectedEventArgs, Task>? disconnected = null;
        client.DisconnectedAsync += Arg.Do<Func<MqttClientDisconnectedEventArgs, Task>>(handler => disconnected = handler);
        await using var connection = new MqttConnection(new MqttConnectionOptions(Role: "drop-log-test", Host: "localhost"),
            "replica", Guid.NewGuid(), logger, client, HostTlsTrust.None, SoleLeader.Provider());

        await disconnected!(new MqttClientDisconnectedEventArgs(true, null!, MqttClientDisconnectReason.SessionTakenOver,
            "another client used this id", [], null!));

        logger.Lines.Should().ContainSingle().Which.Should().Contain("SessionTakenOver").And.Contain("another client used this id");
    }

    [Fact]
    public async Task A_failed_connect_attempt_that_raises_the_event_writes_no_line()
    {
        var logger = new CapturingLogger();
        var client = Substitute.For<IMqttClient>();
        Func<MqttClientDisconnectedEventArgs, Task>? disconnected = null;
        client.DisconnectedAsync += Arg.Do<Func<MqttClientDisconnectedEventArgs, Task>>(handler => disconnected = handler);
        await using var connection = new MqttConnection(new MqttConnectionOptions(Role: "drop-log-test", Host: "localhost"),
            "replica", Guid.NewGuid(), logger, client, HostTlsTrust.None, SoleLeader.Provider());

        await disconnected!(new MqttClientDisconnectedEventArgs(false, null!, MqttClientDisconnectReason.UnspecifiedError, null!, [], null!));

        logger.Lines.Should().BeEmpty();
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
