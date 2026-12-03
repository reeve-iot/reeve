using System.Net;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Egress;

public sealed class PoolEgressAdmissionTests
{
    [Fact]
    public async Task A_host_is_asked_once_and_then_remembered()
    {
        using var rig = new Rig();

        await rig.SendAsync("http://granted.test/one");
        await rig.SendAsync("http://granted.test/two");

        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Should().ContainSingle()
            .Which.Should().Be(new EgressAdmitRequest(rig.InstanceId, "granted.test", 80));
        rig.Inner.Sent.Should().Be(2);
    }

    [Fact]
    public async Task A_refused_host_is_asked_again_every_time()
    {
        using var rig = new Rig();
        rig.Backend.Admit = _ => false;

        var first = await Assert.ThrowsAsync<PluginEgressNotAllowedException>(() => rig.SendAsync("http://outside.test/"));
        var second = await Assert.ThrowsAsync<PluginEgressNotAllowedException>(() => rig.SendAsync("http://outside.test/"));
        rig.Backend.Admit = _ => true;
        await rig.SendAsync("http://outside.test/");

        first.Host.Should().Be("outside.test");
        second.Host.Should().Be("outside.test");
        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Should().HaveCount(3);
        rig.Inner.Sent.Should().Be(1, "a refused request never reaches the inner handler");
    }

    [Fact]
    public async Task Another_port_of_an_admitted_host_is_asked()
    {
        using var rig = new Rig();

        await rig.SendAsync("http://granted.test/");
        await rig.SendAsync("http://granted.test:8080/");
        await rig.SendAsync("https://granted.test/");
        await rig.SendAsync("http://granted.test:8080/again");

        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Select(request => (request.Host, request.Port))
            .Should().Equal(("granted.test", 80), ("granted.test", 8080), ("granted.test", 443));
    }

    [Fact]
    public async Task A_failed_question_fails_the_request_and_is_not_remembered()
    {
        using var rig = new Rig();
        rig.Backend.Before = (_, _, _) => throw new PoolCallException(HostFaultCodes.HostFailed, "the backend failed");

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => rig.SendAsync("http://granted.test/"));
        rig.Backend.Before = null;
        await rig.SendAsync("http://granted.test/");
        await rig.SendAsync("http://granted.test/");

        failure.Message.Should().Be("The backend could not be asked whether the host may be reached.");
        failure.InnerException.Should().BeOfType<HostCallFailedException>().Which.Code.Should().Be(HostFaultCodes.HostFailed);
        failure.InnerException.Should().NotBeOfType<PoolCallException>();
        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Should().HaveCount(2);
        rig.Inner.Sent.Should().Be(2);
    }

    [Fact]
    public async Task A_cancelled_answer_while_the_request_is_not_cancelled_fails_the_request_with_a_http_request_exception()
    {
        using var rig = new Rig();
        rig.Backend.Before = (_, _, _) => throw new OperationCanceledException();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => rig.SendAsync("http://granted.test/"));

        failure.Message.Should().Be("The backend could not be asked whether the host may be reached.");
        failure.InnerException.Should().BeAssignableTo<OperationCanceledException>();
        rig.Inner.Sent.Should().Be(0);
    }

    [Fact]
    public async Task A_cancelled_request_cancels_its_question_and_is_not_remembered()
    {
        using var rig = new Rig();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.Before = async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        var pending = rig.SendAsync("http://granted.test/", cancellation.Token);
        await Guarded.For(entered.Task, "the question");
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Guarded.For(pending, "the cancellation"));
        rig.Backend.Before = null;
        await rig.SendAsync("http://granted.test/");
        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_question_names_the_ascii_form_of_the_host_and_carries_the_owner_and_the_budget()
    {
        using var rig = new Rig();

        await rig.SendAsync("https://bücher.test/");

        var call = rig.Backend.Calls.Should().ContainSingle().Subject;
        call.Request.Should().Be(new EgressAdmitRequest(rig.InstanceId, "xn--bcher-kva.test", 443));
        (call.Options with { Binding = null }).Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Instance(rig.InstanceId)));
    }

    [Fact]
    public async Task A_request_without_a_uri_is_refused()
    {
        using var rig = new Rig();
        using var request = new HttpRequestMessage();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Invoker.SendAsync(request, CancellationToken.None));

        failure.Message.Should().Be("Request URI is required.");
        rig.Backend.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task What_is_remembered_stops_growing_at_its_capacity_and_the_rest_is_asked_each_time()
    {
        using var rig = new Rig();
        for (var number = 0; number < AdmittedEndpoints.Capacity; number++)
        {
            await rig.SendAsync($"http://host-{number}.test/");
        }

        await rig.SendAsync("http://beyond.test/");
        await rig.SendAsync("http://beyond.test/");
        await rig.SendAsync("http://host-0.test/");

        var asked = rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Select(request => request.Host).ToList();
        asked.Count(host => host == "beyond.test").Should().Be(2);
        asked.Count(host => host == "host-0.test").Should().Be(1);
    }

    [Fact]
    public void The_secure_port_of_a_host_is_known_only_while_exactly_one_secure_port_is_admitted()
    {
        var admitted = new AdmittedEndpoints();
        admitted.Remember("plain.test", 80, secure: false);
        admitted.Remember("tls.test", 443, secure: true);
        admitted.Remember("two.test", 443, secure: true);
        admitted.Remember("two.test", 8443, secure: true);
        admitted.Remember("later.test", 8080, secure: false);
        admitted.Admits("later.test", 8080, secure: true);

        admitted.TryGetSecurePort("plain.test", out _).Should().BeFalse();
        admitted.TryGetSecurePort("tls.test", out var tlsPort).Should().BeTrue();
        tlsPort.Should().Be(443);
        admitted.TryGetSecurePort("TLS.test", out _).Should().BeTrue("host names are compared without regard to case");
        admitted.TryGetSecurePort("two.test", out _).Should().BeFalse("two ports are ambiguous");
        admitted.TryGetSecurePort("later.test", out var laterPort).Should().BeTrue();
        laterPort.Should().Be(8080);
        admitted.TryGetSecurePort("unknown.test", out _).Should().BeFalse();
    }

    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            Invoker = new HttpMessageInvoker(new PoolEgressAdmissionHandler(InstanceId, new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), Backend), new AdmittedEndpoints())
            {
                InnerHandler = Inner,
            });
        }

        public Guid InstanceId { get; } = Guid.NewGuid();

        public EgressBackend Backend { get; } = new();

        public CountingHandler Inner { get; } = new();

        public HttpMessageInvoker Invoker { get; }

        public async Task SendAsync(string url, CancellationToken cancellationToken = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await Invoker.SendAsync(request, cancellationToken);
        }

        public void Dispose() => Invoker.Dispose();
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private int sent;

        public int Sent => Volatile.Read(ref sent);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref sent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
