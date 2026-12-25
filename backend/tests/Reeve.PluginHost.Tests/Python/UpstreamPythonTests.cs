using System.Globalization;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Python;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Python;

public sealed class UpstreamPythonTests(UpstreamPythons pythons) : IClassFixture<UpstreamPythons>
{
    private const string PluginsVariable = "REEVE_TEST_PYTHON_PLUGINS";

    private static readonly string? Plugins = Environment.GetEnvironmentVariable(PluginsVariable);

    public static TheoryData<string> Versions => [.. UpstreamPythons.Versions.Select(static choice => choice.Name)];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upstream_names_a_build_of_every_version_a_pool_offers()
    {
        SkipOutsideTheImage();
        var source = new PythonSource(null).List;
        using var http = new HttpClient();
        var list = await http.GetStringAsync(source, Token);

        var missing = UpstreamPythons.Versions.Where(choice => PythonArchive.Newest(list, choice) is null).ToList();

        Assert.True(missing.Count == 0, $"A pool finds no build of {string.Join(", ", missing)} for {PythonArchive.Machine} in {source}. "
            + $"Upstream dropped the version or changed its names. The list has:\n{string.Join('\n', missing.SelectMany(choice => NamesIn(list, choice.Name)))}");
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task The_example_of_the_sdk_runs_on_a_python_from_upstream(string version)
    {
        SkipOutsideTheImage();
        await using var lamp = new LampSimulator();
        await using var plugin = await PluginInImage.StartAsync("lamp", Path.Combine(Plugins!, "lamp"), pythons.Of(version), new()
        {
            ["address"] = "127.0.0.1",
            ["port"] = lamp.Port.ToString(CultureInfo.InvariantCulture),
        });

        await plugin.CommandAsync(LampSimulator.Id, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)));

        plugin.Health.Status.Should().Be(PluginHealthStatus.Healthy, plugin.Health.Message);
        plugin.HostCalls.Should().Contain(static call => call.Target == BaselineTargets.DeviceEvent && call.Payload.Contains(LampSimulator.Id));
        lamp.IsOn.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Compiled_packages_and_https_work_on_a_python_from_upstream(string version)
    {
        SkipOutsideTheImage();
        using var authority = new TestCa();
        using var certificate = authority.IssueServer();
        await using var server = new LoopbackTlsServer(certificate);
        await using var plugin = await PluginInImage.StartAsync("probe", Path.Combine(Plugins!, "probe"), pythons.Of(version), new()
        {
            ["authority"] = authority.Pem,
            ["port"] = server.Port.ToString(CultureInfo.InvariantCulture),
        });

        TestContext.Current.TestOutputHelper!.WriteLine(plugin.Health.Message!);
        plugin.Health.Status.Should().Be(PluginHealthStatus.Healthy, plugin.Health.Message);
        plugin.Health.Message.Should().StartWith($"Python {(await pythons.Of(version).InstallationAsync()).Version},");
        server.Requests.Should().Be(1);
    }

    private static void SkipOutsideTheImage() =>
        Assert.SkipWhen(Plugins is null, $"This test needs the image of the pool and downloads from upstream. test-upstream-python.sh runs it and sets {PluginsVariable}.");

    private static IEnumerable<string> NamesIn(string list, string version) =>
        list.Split('\n').Where(line => line.Contains($"-{version}.", StringComparison.Ordinal) && line.Contains(PythonArchive.Machine, StringComparison.Ordinal));
}
