using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Infrastructure.Security;
using Sentry;

namespace Reeve.Api.Tests.Telemetry;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ErrorReportingCollection
{
    public const string Name = "Error reporting";
}

[Collection(ErrorReportingCollection.Name)]
public sealed class ErrorReportingTests
{
    private const string Dsn = "https://public@errors.example.com/7";

    [Fact]
    public void Nothing_configured_reads_as_both_sides_off()
    {
        var options = ErrorReportingOptions.Read(Config());

        options.Backend.Enabled.Should().BeFalse();
        options.Frontend.Enabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("Backend")]
    [InlineData("Frontend")]
    public void A_side_switched_on_without_a_dsn_refuses_startup(string side)
    {
        var read = () => ErrorReportingOptions.Read(Config(($"ErrorReporting:{side}:Enabled", "true")));

        read.Should().Throw<InvalidOperationException>().WithMessage($"*{side}.Dsn*");
    }

    [Theory]
    [InlineData("errors.example.com/7")]
    [InlineData("https://errors.example.com/7")]
    [InlineData("https://public@errors.example.com/")]
    [InlineData("ftp://public@errors.example.com/7")]
    [InlineData("https://37049781-b6f8-4cc9-a2ea-3f8b5cddd8f3@errors.example.com/7")]
    public void A_value_that_is_not_a_dsn_refuses_startup(string dsn)
    {
        var read = () => ErrorReportingOptions.Read(Config(
            ("ErrorReporting:Frontend:Enabled", "true"), ("ErrorReporting:Frontend:Dsn", dsn)));

        read.Should().Throw<InvalidOperationException>().WithMessage("*Frontend.Dsn*");
    }

    [Theory]
    [InlineData("errors")]
    [InlineData("//evil.example.com/tunnel")]
    [InlineData("https://evil.example.com/tunnel")]
    [InlineData("/\\evil.example.com")]
    public void A_tunnel_off_the_applications_own_host_refuses_startup(string tunnel)
    {
        var read = () => ErrorReportingOptions.Read(Config(
            ("ErrorReporting:Frontend:Enabled", "true"), ("ErrorReporting:Frontend:Dsn", Dsn),
            ("ErrorReporting:Frontend:Tunnel", tunnel)));

        read.Should().Throw<InvalidOperationException>().WithMessage("*Frontend.Tunnel*");
    }

    [Fact]
    public void Client_config_carries_the_browser_settings_only_when_the_frontend_is_on()
    {
        var version = Substitute.For<IAppVersionProvider>();
        version.InformationalVersion.Returns("3.8.0+abc");
        var on = ErrorReportingOptions.Read(Config(
            ("ErrorReporting:Environment", "home"), ("ErrorReporting:Frontend:Enabled", "true"),
            ("ErrorReporting:Frontend:Dsn", Dsn), ("ErrorReporting:Frontend:Tunnel", "/errors"),
            ("ErrorReporting:Backend:Dsn", "https://secret-project@errors.example.com/8")));
        var off = ErrorReportingOptions.Read(Config(("ErrorReporting:Frontend:Dsn", Dsn)));

        Body(new ClientConfigController(on, version)).ErrorReporting.Should()
            .Be(new FrontendErrorReportingResponse(Dsn, "/errors", "home", "3.8.0+abc"));
        Body(new ClientConfigController(off, version)).ErrorReporting.Should().BeNull();
    }

    [Fact]
    public async Task Backend_events_reach_an_allowed_service_through_the_egress_guard()
    {
        using var server = new FakeSentry();
        var recorder = Substitute.For<IBlockedEgressRecorder>();
        var client = BackendClient(server, recorder, privateHosts: ["localhost"]);

        client.CaptureException(new TimeZoneNotFoundException("reported"));
        await client.FlushAsync(TimeSpan.FromSeconds(10));

        server.Envelopes.Should().ContainSingle().Which.Should().Contain(nameof(TimeZoneNotFoundException));
        recorder.DidNotReceive().Record(Arg.Any<BlockedEgressSignal>());
    }

    [Fact]
    public async Task A_private_service_off_the_allowlist_is_refused_and_attributed()
    {
        using var server = new FakeSentry();
        var recorder = Substitute.For<IBlockedEgressRecorder>();
        var client = BackendClient(server, recorder, privateHosts: []);

        client.CaptureException(new TimeZoneNotFoundException("reported"));
        await client.FlushAsync(TimeSpan.FromSeconds(10));

        server.Envelopes.Should().BeEmpty();
        recorder.Received().Record(Arg.Is<BlockedEgressSignal>(s => s.Subsystem == ErrorReportingRegistration.EgressSubsystem));
    }

    [Fact]
    public async Task Switching_the_backend_on_adds_no_trace_headers_to_other_outbound_clients()
    {
        using var server = new FakeSentry();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ErrorReporting:Backend:Enabled"] = "true",
            ["ErrorReporting:Backend:Dsn"] = server.Dsn,
        });
        AddGuard(builder.Services, Substitute.For<IBlockedEgressRecorder>(), ["localhost"]);
        builder.Services.AddSingleton(Substitute.For<IAppVersionProvider>());
        builder.AddReeveErrorReporting();
        builder.Services.AddHttpClient("plugin");
        await using var app = builder.Build();
        await app.StartAsync();

        using var span = SentrySdk.StartTransaction("automation", "run");
        SentrySdk.ConfigureScope(scope => scope.Transaction = span);
        await app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("plugin")
            .GetAsync(new Uri(server.BaseAddress, "vendor/api?token=x"));

        server.Requests.Should().ContainSingle().Which.Headers.AllKeys.Should()
            .NotContain(key => key == "sentry-trace" || key == "baggage");
        await app.StopAsync();
    }

    private static ClientConfigResponse Body(ClientConfigController controller) =>
        (ClientConfigResponse)((Microsoft.AspNetCore.Mvc.OkObjectResult)controller.Get().Result!).Value!;

    private static SentryClient BackendClient(FakeSentry server, IBlockedEgressRecorder recorder, string[] privateHosts)
    {
        var services = new ServiceCollection();
        AddGuard(services, recorder, privateHosts);
        var provider = services.BuildServiceProvider();
        var options = ErrorReportingOptions.Read(Config(
            ("ErrorReporting:Backend:Enabled", "true"), ("ErrorReporting:Backend:Dsn", server.Dsn)));
        var sentry = new SentryOptions();
        ErrorReportingRegistration.ConfigureBackend(sentry, options, "test", () => ErrorReportingRegistration.CreateTransport(provider));
        return new SentryClient(sentry);
    }

    private static void AddGuard(IServiceCollection services, IBlockedEgressRecorder recorder, string[] privateHosts)
    {
        var guardOptions = Options.Create(new SsrfGuardOptions());
        var allowlist = ManagedEgress.Build(new ManagedEgressOptions
        {
            Entries = [.. privateHosts.Select(host => new ManagedEgressEntryOptions { Kind = "PrivateHost", Pattern = host })],
        });
        services.AddSingleton(guardOptions);
        services.AddSingleton(new SsrfGuard(guardOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: new FixedAllowlist(allowlist)));
        services.AddSingleton(recorder);
        services.AddSingleton<OpenEgressAlerts>();
    }

    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    private sealed class FixedAllowlist(EgressAllowlistSnapshot snapshot) : IEgressAllowlistProvider
    {
        public EgressAllowlistSnapshot Current { get; } = snapshot;
    }

    private sealed class FakeSentry : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly List<string> _envelopes = [];
        private readonly List<HttpListenerRequest> _requests = [];

        public FakeSentry()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            BaseAddress = new Uri($"http://localhost:{port}/");
            _listener.Prefixes.Add(BaseAddress.ToString());
            _listener.Start();
            _ = Task.Run(Serve);
        }

        public Uri BaseAddress { get; }

        public string Dsn => $"http://public@localhost:{BaseAddress.Port}/1";

        public IReadOnlyList<string> Envelopes { get { lock (_envelopes) return [.. _envelopes]; } }

        public IReadOnlyList<HttpListenerRequest> Requests { get { lock (_requests) return [.. _requests]; } }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }

                Stream body = context.Request.InputStream;
                if (context.Request.Headers["Content-Encoding"] == "gzip") body = new GZipStream(body, CompressionMode.Decompress);
                var text = await new StreamReader(body).ReadToEndAsync();
                if (context.Request.Url!.AbsolutePath.EndsWith("/envelope/", StringComparison.Ordinal))
                    lock (_envelopes) _envelopes.Add(text);
                else
                    lock (_requests) _requests.Add(context.Request);
                context.Response.StatusCode = 200;
                context.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
