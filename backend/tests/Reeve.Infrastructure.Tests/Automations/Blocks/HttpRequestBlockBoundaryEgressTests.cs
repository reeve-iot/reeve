using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class HttpRequestBlockBoundaryEgressTests
{
    private sealed class FakeRecorder : IBlockedEgressRecorder
    {
        public readonly List<BlockedEgressSignal> Signals = new();
        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private static (ServiceProvider Provider, FakeRecorder Recorder) BuildServices(SsrfGuard guard)
    {
        var recorder = new FakeRecorder();
        var services = new ServiceCollection();
        services.AddHttpClient("workflow-http-request")
            .ConfigurePrimaryHttpMessageHandler(_ =>
                guard.CreateGuardedHandler(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), allowAutoRedirect: false));
        services.AddSingleton(guard);
        services.AddSingleton<IBlockedEgressRecorder>(recorder);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IWorkflowHttpCallRecorder, WorkflowHttpCallRecorder>();
        services.AddSingleton<OpenEgressAlerts>();
        return (services.BuildServiceProvider(), recorder);
    }

    private static WorkflowBlockContext Context(ServiceProvider provider, Guid exec, Guid actor) =>
        new()
        {
            ExecutionId = exec,
            UserId = actor,
            Logger = NullLogger.Instance,
            Services = provider,
        };

    [Fact]
    public async Task ValidateUrl_boundary_block_records_exactly_one_workflow_http_signal_and_preserves_behavior()
    {
        var guard = Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.GuardWith(
            new Reeve.Infrastructure.Tests.Security.TestAllowlist { AllowedHosts = ["allowed.example.com"] });
        var (provider, recorder) = BuildServices(guard);
        var executionId = Guid.NewGuid();
        var actorId = Guid.NewGuid();

        var result = await new SsrfGuardedHttpRequestBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "https://evil.example.com/x", ["Method"] = "GET" },
            Context(provider, executionId, actorId),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Body"]).Should().Contain("Request blocked");

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:workflow-http");
        signal.Reason.Should().Be(nameof(SsrfBlockReason.HostNotAllowlisted));
        signal.Host.Should().Be("evil.example.com");
        signal.WorkflowExecutionId.Should().Be(executionId);
        signal.ActorUserId.Should().Be(actorId);
    }

    [Fact]
    public async Task Connect_time_private_ip_block_records_exactly_one_signal_with_structured_reason()
    {
        var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var (provider, recorder) = BuildServices(guard);
        var executionId = Guid.NewGuid();
        var actorId = Guid.NewGuid();

        var result = await new SsrfGuardedHttpRequestBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "http://127.0.0.1/admin", ["Method"] = "GET", ["TimeoutSeconds"] = 5L },
            Context(provider, executionId, actorId),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["StatusCode"].Should().Be(0);

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:workflow-http");
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.Host.Should().Be("127.0.0.1");
        signal.WorkflowExecutionId.Should().Be(executionId);
        signal.ActorUserId.Should().Be(actorId);
    }
}
