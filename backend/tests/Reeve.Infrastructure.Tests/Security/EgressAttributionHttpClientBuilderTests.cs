using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressAttributionHttpClientBuilderTests
{
    private sealed class FakeRecorder : IBlockedEgressRecorder
    {
        public readonly List<BlockedEgressSignal> Signals = new();
        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private sealed class ThrowingPrimaryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new SsrfBlockedException(SsrfBlockReason.HostNotAllowlisted, "evil.example.com", 443,
                IPAddress.Parse("203.0.113.9"), "off-allowlist");
    }

    [Fact]
    public async Task AddEgressAttribution_composes_a_handler_that_records_and_rethrows_via_the_factory()
    {
        var recorder = new FakeRecorder();
        var services = new ServiceCollection();
        services.AddSingleton<IBlockedEgressRecorder>(recorder);
        services.AddHttpClient("test-egress")
            .ConfigurePrimaryHttpMessageHandler(() => new ThrowingPrimaryHandler())
            .AddEgressAttribution("core:test");

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("test-egress");

        await ((Func<Task>)(() => client.GetAsync("https://evil.example.com/x")))
            .Should().ThrowAsync<SsrfBlockedException>();

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:test");
        signal.Reason.Should().Be(nameof(SsrfBlockReason.HostNotAllowlisted));
        signal.Host.Should().Be("evil.example.com");
    }
}
