using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class RemoteOAuthRefreshContextsTests
{
    private const string Secret = "client-secret-that-must-not-be-logged";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly OAuthRefreshContext Context = new("https://provider.example.com/token", "client-1", Secret);

    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly ScriptedPooledInstance pooled = new(Guid.NewGuid());
    private readonly List<(LogLevel Level, string Text)> logged = [];
    private readonly RemoteOAuthRefreshContexts contexts;

    public RemoteOAuthRefreshContextsTests()
    {
        manager.GetPlugin(pooled.InstanceId).Returns(pooled.Instance);
        contexts = new RemoteOAuthRefreshContexts(new Lazy<IPluginInstanceManager>(manager), new CapturingLogger(logged));
    }

    [Fact]
    public async Task The_context_the_instance_holds_in_its_pool_is_read_with_one_call_on_the_instance()
    {
        pooled.Answers(new OAuthRefreshContextAnswer(Context));

        var read = await contexts.ReadAsync(pooled.InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().Be(Context);
        pooled.Targets.Should().Equal(OAuthTargets.RefreshContextRead);
        logged.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_whose_pool_holds_no_context_answers_none_and_nothing_is_logged()
    {
        pooled.Answers(new OAuthRefreshContextAnswer(null));

        var read = await contexts.ReadAsync(pooled.InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        logged.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_that_is_not_a_pooled_instance_is_not_called()
    {
        manager.GetPlugin(pooled.InstanceId).Returns(Substitute.For<IReevePlugin>());

        var read = await contexts.ReadAsync(pooled.InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        pooled.Targets.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_the_manager_does_not_hold_is_not_called()
    {
        manager.GetPlugin(pooled.InstanceId).Returns((IReevePlugin?)null);

        var read = await contexts.ReadAsync(pooled.InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        pooled.Targets.Should().BeEmpty();
    }

    [Theory]
    [InlineData("plugin_instance_unknown")]
    [InlineData("session_ended")]
    [InlineData("deadline_exceeded")]
    [InlineData("handler_failed")]
    public async Task A_call_that_fails_ends_in_a_warning_that_names_the_code_and_no_context(string code)
    {
        pooled.Fails(new PooledPluginCallException(code, $"the call failed with the secret {Secret}"));

        var read = await contexts.ReadAsync(pooled.InstanceId, CancellationToken.None).WaitAsync(Guard);

        read.Should().BeNull();
        var warning = logged.Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Text.Should().Contain(pooled.InstanceId.ToString()).And.Contain(code).And.NotContain(Secret);
    }

    [Fact]
    public async Task The_cancellation_of_the_caller_is_not_a_failed_read()
    {
        using var stop = new CancellationTokenSource();
        pooled.Script(async token =>
        {
            await stop.CancelAsync();
            token.ThrowIfCancellationRequested();
            return new OAuthRefreshContextAnswer(Context);
        });

        var read = () => contexts.ReadAsync(pooled.InstanceId, stop.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        logged.Should().BeEmpty();
    }

    [Fact]
    public void The_answer_does_not_print_the_secret()
    {
        var printed = new OAuthRefreshContextAnswer(Context).ToString();

        printed.Should().NotContain(Secret);
    }

    private sealed class CapturingLogger(List<(LogLevel, string)> entries) : ILogger<RemoteOAuthRefreshContexts>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Add((logLevel, formatter(state, exception) + exception));
    }
}
