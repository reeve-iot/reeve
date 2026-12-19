using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledOAuthRefreshContextTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly OAuthRefreshContext Context = new("https://provider.example/token", "client-id", "client-secret");

    [Fact]
    public async Task A_context_registered_in_start_is_read_from_the_pool_and_never_crosses_to_the_backend()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.register"), ("facade-arg", Registration(instanceId)));
        await instance.Plugin.StartAsync(CancellationToken.None);

        var read = await ReadAsync(instance);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Failed.Should().BeFalse();
        read.Should().Be(Context);
        PluginOAuthRefreshContexts.TryGet(instanceId, out _).Should().BeFalse("the backend keeps no copy of the context");
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_context_registered_after_start_is_read_too()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        using var gates = new TemporaryGates();
        var gate = gates.Path("late");
        var instanceId = Guid.NewGuid();
        var instance = rig.NewInstance(
            instanceId,
            ("probe", probe.Path),
            ("facade", "oauth.register-late"),
            ("facade-gate", gate),
            ("facade-arg", Registration(instanceId)));

        try
        {
            await instance.Plugin.StartAsync(CancellationToken.None);
            (await ReadAsync(instance)).Should().BeNull();
            File.WriteAllText(gate, "go");
            await AwaitLineAsync(probe, "late-done");
        }
        finally
        {
            File.WriteAllText(gate, "go");
        }

        probe.Lines().Should().Contain("late-registered").And.NotContain(line => line.StartsWith("late-failed", StringComparison.Ordinal));
        (await ReadAsync(instance)).Should().Be(Context);
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task Registering_for_another_instance_is_refused_in_the_pool_and_the_pool_holds_nothing()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        var other = Guid.NewGuid();
        var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.register"), ("facade-arg", Registration(other)));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(InvalidOperationException));
        (await ReadAsync(instance)).Should().BeNull();
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_removed_context_is_no_longer_read()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.register-and-remove"), ("facade-arg", Registration(instanceId)));

        await instance.Plugin.StartAsync(CancellationToken.None);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Failed.Should().BeFalse();
        (await ReadAsync(instance)).Should().BeNull();
        await instance.Plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_context_is_gone_when_the_instance_is_disposed_and_the_read_is_skipped_with_a_warning_naming_no_secret()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instanceId = Guid.NewGuid();
        var instance = rig.NewInstance(instanceId, ("probe", probe.Path), ("facade", "oauth.register"), ("facade-arg", Registration(instanceId)));
        await instance.Plugin.StartAsync(CancellationToken.None);
        (await ReadAsync(instance)).Should().Be(Context);

        await instance.Plugin.DisposeAsync();
        var logged = new List<string>();
        var read = await ReadAsync(instance, logged);

        read.Should().BeNull();
        logged.Should().ContainSingle().Which.Should().Contain(instanceId.ToString()).And.NotContain(Context.ClientSecret);
    }

    private static async Task<OAuthRefreshContext?> ReadAsync(PooledRig.RigInstance instance, List<string>? logged = null)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(instance.Plugin.InstanceId).Returns(instance.Plugin);
        var contexts = new RemoteOAuthRefreshContexts(new Lazy<IPluginInstanceManager>(manager), new CapturingLogger(logged ?? []));
        return await contexts.ReadAsync(instance.Plugin.InstanceId, CancellationToken.None).WaitAsync(Guard);
    }

    private static string Registration(Guid instanceId) =>
        JsonSerializer.Serialize(new { instanceId, context = Context }, JsonSerializerOptions.Web);

    private static async Task AwaitLineAsync(ProbeFile probe, string line)
    {
        try
        {
            await probe.WaitForLineAsync(line);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The fixture plugin never wrote '{line}' to its probe within {Guard.TotalSeconds:0} s; it wrote: {string.Join(" | ", probe.Lines())}");
        }
    }

    private sealed class CapturingLogger(List<string> entries) : Microsoft.Extensions.Logging.ILogger<RemoteOAuthRefreshContexts>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Add(formatter(state, exception) + exception);
    }

    private sealed class TemporaryGates : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("pool-gate-").FullName;

        public string Path(string name) => System.IO.Path.Combine(directory, name);

        public void Dispose() => Directory.Delete(directory, true);
    }
}
