using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmHostImportsNeverCrashTheHostTests(ITestOutputHelper output)
{
    private const string NotificationTypeId = "reeve.example.notification-webhook";
    private const string CacheTypeId = "reeve.example.cache-probe";

    private static readonly string NotificationFixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "notification-webhook.wasm"));

    private static readonly string CacheFixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "cache-probe.wasm"));

    private static PluginManifestPermissions Perms(params string[] codes) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static async Task<WasmPluginDescriptor> DescribeFixtureAsync(ExtismWasmRuntime runtime, string fixturePath)
    {
        var probe = runtime.LoadModule(fixturePath, new WasmModuleOptions());
        return await runtime.DescribeAsync(probe, CancellationToken.None);
    }

    [Fact]
    public async Task A_call_cancelled_inside_http_fetch_ends_as_a_cancellation_and_the_host_lives()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime, NotificationFixturePath);

        using var cts = new CancellationTokenSource();
        var handler = new SwitchableHandler
        {
            BeforeRespond = () =>
            {
                cts.Cancel();
                Thread.Sleep(200);
            },
        };
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(handler));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(egress);

        var factory = new WasmPluginFactoryProxy(NotificationTypeId, NotificationFixturePath, descriptor, Perms("http.outbound"), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        IReadOnlyCollection<NotificationChannelResult> results = [];
        var thrown = await Record.ExceptionAsync(
            async () => results = await plugin.TestNotificationAsync("t", "m", cancellationToken: cts.Token));
        Dump(thrown, results);

        cts.IsCancellationRequested.Should().BeTrue();
        thrown.Should().BeAssignableTo<OperationCanceledException>()
            .Which.CancellationToken.Should().Be(cts.Token);
        results.Should().BeEmpty();
    }

    [Fact]
    public async Task The_instance_answers_the_next_call_after_a_cancelled_one()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime, NotificationFixturePath);

        using var cts = new CancellationTokenSource();
        var handler = new SwitchableHandler
        {
            BeforeRespond = () =>
            {
                cts.Cancel();
                Thread.Sleep(200);
            },
        };
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(handler));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(egress);

        var factory = new WasmPluginFactoryProxy(NotificationTypeId, NotificationFixturePath, descriptor, Perms("http.outbound"), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var cancelled = await Record.ExceptionAsync(
            () => plugin.TestNotificationAsync("t", "m", cancellationToken: cts.Token));

        handler.BeforeRespond = null;
        var next = await plugin.TestNotificationAsync("t", "m");
        Dump(cancelled, next);

        cancelled.Should().BeAssignableTo<OperationCanceledException>();
        next.Should().ContainSingle();
        next.Single().Success.Should().BeTrue("the instance must still serve calls after a cancelled one");
    }

    [Fact]
    public async Task An_http_fetch_body_over_the_limit_reaches_the_guest_as_a_host_error()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime, NotificationFixturePath);

        var handler = new SwitchableHandler
        {
            Respond = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[WasmCapabilityHostFunctions.MaxHttpFetchBodyBytes + 1]),
            },
        };
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(handler));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(egress);

        var factory = new WasmPluginFactoryProxy(NotificationTypeId, NotificationFixturePath, descriptor, Perms("http.outbound"), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        IReadOnlyCollection<NotificationChannelResult> results = [];
        var thrown = await Record.ExceptionAsync(async () => results = await plugin.TestNotificationAsync("t", "m"));

        results.Should().ContainSingle();
        var refused = results.Single();
        refused.Success.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("host_error");

        handler.Respond = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        var next = await plugin.TestNotificationAsync("t", "m");
        Dump(thrown, results.Concat(next).ToList());

        next.Should().ContainSingle(r => r.Success);
    }

    [Fact]
    public async Task A_cache_reply_larger_than_guest_memory_fails_the_call_and_the_host_lives()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime, CacheFixturePath);

        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new HugeCache());

        var factory = new WasmPluginFactoryProxy(CacheTypeId, CacheFixturePath, descriptor, Perms(PluginPermissions.Cache), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        IReadOnlyCollection<NotificationChannelResult> results = [];
        var thrown = await Record.ExceptionAsync(async () => results = await plugin.TestNotificationAsync("t", "m"));
        Dump(thrown, results);

        thrown.Should().BeNull("a reply the guest cannot hold fails the call, not the host");
        results.Should().ContainSingle();
        results.Single().Success.Should().BeFalse();
    }

    private void Dump(Exception? thrown, IEnumerable<NotificationChannelResult> results)
    {
        var failure = thrown is null ? "none" : $"{thrown.GetType().Name}: {thrown.Message}";
        var channels = string.Join(" | ", results.Select(r => $"{r.ChannelName} success={r.Success} error={r.ErrorMessage}"));
        output.WriteLine($"thrown={failure}; channels={channels}");
    }

    private sealed class SwitchableHandler : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Respond { get; set; } =
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

        public Action? BeforeRespond { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            BeforeRespond?.Invoke();
            return Task.FromResult(Respond());
        }
    }

    private sealed class HugeCache : IPluginDistributedCache
    {
        private static readonly string Huge = new('x', 40 * 1024 * 1024);

        public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult<string?>(Huge);

        public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct) => Task.CompletedTask;

        public Task<string?> GetDeleteAsync(string key, CancellationToken ct) => Task.FromResult<string?>(Huge);

        public Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct) => Task.FromResult(true);

        public Task RemoveAsync(string key, CancellationToken ct) => Task.CompletedTask;
    }
}
