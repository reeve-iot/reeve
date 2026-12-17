using System.Buffers.Text;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class ConnectedPoolProcessTests
{
    private const int HeartbeatSeconds = 5;
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task The_real_pool_host_connects_and_answers_a_ping()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        await using var process = ConnectedPoolProcess.Start(Variables(gateway));
        var connection = await gateway.NextAsync();
        var stream = await connection.AcceptAsync();

        var result = await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, HeartbeatSeconds, _ => null, TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);
        await using var session = new PoolSession(stream, stream, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        using var stop = new CancellationTokenSource();
        var run = session.RunAsync(stop.Token);
        var response = await session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse);
        await session.CallAsync(PoolTargets.Shutdown, new PoolShutdown(null), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty);
        await stop.CancelAsync();
        await run.WaitAsync(HangGuard);
        await stream.DisposeAsync();

        connection.Path.Should().Be("/ws/pools/garage");
        (connection.Authorization == "Bearer " + token).Should().BeTrue("the dial carries the bearer token");
        result.Hello!.ProcessId.Should().Be(process.ProcessId);
        response.ProcessId.Should().Be(process.ProcessId);
        response.Build.Should().Be(PoolBuild.Current);
        (await process.ExitCodeAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_connected_pool_starts_each_log_line_with_a_utc_timestamp()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        await using var process = ConnectedPoolProcess.Start(Variables(gateway));
        var connection = await gateway.NextAsync();
        var stream = await connection.AcceptAsync();
        await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, HeartbeatSeconds, _ => null, TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);
        await process.WaitForErrorAsync("accepted the handshake");

        var line = process.ErrorText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Single(candidate => candidate.Contains("accepted the handshake", StringComparison.Ordinal));
        await stream.DisposeAsync();

        line.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z ");
    }

    [Fact]
    public async Task It_exits_with_four_when_the_socket_closes()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        await using var process = ConnectedPoolProcess.Start(Variables(gateway));
        var connection = await gateway.NextAsync();
        var stream = await connection.AcceptAsync();
        await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, HeartbeatSeconds, _ => null, TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);

        await stream.DisposeAsync();

        (await process.ExitCodeAsync()).Should().Be(4);
    }

    [Fact]
    public async Task It_exits_with_two_and_names_the_variable_when_the_url_is_missing()
    {
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.TokenVariable] = token,
        };
        await using var process = ConnectedPoolProcess.Start(variables);

        var exitCode = await process.ExitCodeAsync();

        exitCode.Should().Be(2);
        process.ErrorText.Contains(token, StringComparison.Ordinal).Should().BeFalse("the error text holds no secret");
        process.ErrorText.Should().Contain(PoolConnectSettings.UrlVariable);
    }

    [Fact]
    public async Task It_exits_with_two_and_names_the_variable_when_the_files_directory_is_missing()
    {
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.UrlVariable] = "ws://127.0.0.1:9",
            [PoolConnectSettings.TokenVariable] = token,
        };
        await using var process = ConnectedPoolProcess.Start(variables, addFilesDirectory: false);

        var exitCode = await process.ExitCodeAsync();

        exitCode.Should().Be(2);
        process.ErrorText.Should().Contain(PoolConnectSettings.FilesDirectoryVariable);
        process.ErrorText.Contains(token, StringComparison.Ordinal).Should().BeFalse("the error text holds no secret");
    }

    [Fact]
    public async Task A_files_directory_that_is_a_link_ends_the_process_with_exit_code_2_and_a_line_that_names_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "pool-files-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            var target = Path.Combine(root, "target");
            Directory.CreateDirectory(target);
            await File.WriteAllTextAsync(Path.Combine(target, "kept.txt"), "kept");
            var filesDirectory = Path.Combine(root, "base", "reeve-pool-files", "garage");
            Directory.CreateDirectory(Path.GetDirectoryName(filesDirectory)!);
            Directory.CreateSymbolicLink(filesDirectory, target);
            var variables = new Dictionary<string, string>
            {
                [PoolConnectSettings.PoolIdVariable] = "garage",
                [PoolConnectSettings.UrlVariable] = "ws://127.0.0.1:9",
                [PoolConnectSettings.TokenVariable] = token,
                [PoolConnectSettings.FilesDirectoryVariable] = Path.Combine(root, "base"),
            };
            await using var process = ConnectedPoolProcess.Start(variables);

            var exitCode = await process.ExitCodeAsync();

            exitCode.Should().Be(2);
            process.ErrorText.Should().Contain(filesDirectory);
            process.ErrorText.Contains(token, StringComparison.Ordinal).Should().BeFalse("the error text holds no secret");
            File.ReadAllText(Path.Combine(target, "kept.txt")).Should().Be("kept");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_files_directory_is_emptied_before_the_first_dial()
    {
        var root = Path.Combine(Path.GetTempPath(), "pool-files-empty-" + Guid.NewGuid().ToString("N"));
        try
        {
            var filesDirectory = Path.Combine(root, "reeve-pool-files", "garage");
            Directory.CreateDirectory(filesDirectory);
            await File.WriteAllTextAsync(Path.Combine(filesDirectory, "stale.dll"), "stale");
            await File.WriteAllTextAsync(Path.Combine(root, "reeve-pool-files", "beside.txt"), "kept");
            await using var gateway = await LoopbackPoolGateway.StartAsync();
            var variables = Variables(gateway);
            variables[PoolConnectSettings.FilesDirectoryVariable] = root;
            await using var process = ConnectedPoolProcess.Start(variables);

            await gateway.NextAsync();

            Directory.EnumerateFileSystemEntries(filesDirectory).Should().BeEmpty();
            File.Exists(Path.Combine(root, "reeve-pool-files", "beside.txt")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_ready_marker_left_by_an_earlier_process_is_gone_before_the_first_dial()
    {
        var root = Path.Combine(Path.GetTempPath(), "pool-ready-stale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var marker = Path.Combine(root, "ready");
            await File.WriteAllTextAsync(marker, string.Empty);
            await using var gateway = await LoopbackPoolGateway.StartAsync();
            var variables = Variables(gateway);
            variables[PoolConnectSettings.ReadyFileVariable] = marker;
            await using var process = ConnectedPoolProcess.Start(variables);

            await gateway.NextAsync();

            File.Exists(marker).Should().BeFalse("the process deletes the marker before it dials");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_ready_marker_is_not_written_for_an_accepted_session_while_the_silo_cannot_start_and_stays_absent_when_the_session_has_ended()
    {
        var root = Path.Combine(Path.GetTempPath(), "pool-ready-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var marker = Path.Combine(root, "ready");
            await using var gateway = await LoopbackPoolGateway.StartAsync();
            var variables = Variables(gateway);
            variables[PoolConnectSettings.ReadyFileVariable] = marker;
            await using var process = ConnectedPoolProcess.Start(variables);
            var connection = await gateway.NextAsync();
            var stream = await connection.AcceptAsync();
            File.Exists(marker).Should().BeFalse("the session is not accepted yet");
            await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, HeartbeatSeconds, _ => null, TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);
            await process.WaitForErrorAsync("accepted the handshake");

            var whileRunning = File.Exists(marker);
            await stream.DisposeAsync();
            var exitCode = await process.ExitCodeAsync();

            whileRunning.Should().BeFalse("the session is accepted but the gateway serves no pool cluster, so the silo is not active");
            exitCode.Should().Be(4);
            File.Exists(marker).Should().BeFalse("the session has ended");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_ready_file_that_is_a_relative_path_ends_the_process_with_exit_code_2_and_a_line_that_names_the_variable()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        var variables = Variables(gateway);
        variables[PoolConnectSettings.ReadyFileVariable] = "ready";
        await using var process = ConnectedPoolProcess.Start(variables);

        var exitCode = await process.ExitCodeAsync();

        exitCode.Should().Be(2);
        process.ErrorText.Should().Contain(PoolConnectSettings.ReadyFileVariable);
        process.ErrorText.Contains(token, StringComparison.Ordinal).Should().BeFalse("the error text holds no secret");
        gateway.HasPending.Should().BeFalse("the process never dialled");
    }

    [Fact]
    public async Task A_ready_file_in_a_directory_that_does_not_exist_ends_the_process_with_exit_code_2_and_a_line_that_names_the_variable()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        var variables = Variables(gateway);
        variables[PoolConnectSettings.ReadyFileVariable] = Path.Combine(Path.GetTempPath(), "pool-ready-missing-" + Guid.NewGuid().ToString("N"), "ready");
        await using var process = ConnectedPoolProcess.Start(variables);

        var exitCode = await process.ExitCodeAsync();

        exitCode.Should().Be(2);
        process.ErrorText.Should().Contain(PoolConnectSettings.ReadyFileVariable);
        gateway.HasPending.Should().BeFalse("the process never dialled");
    }

    [Fact]
    public async Task Without_settings_it_exits_with_two_and_names_the_variables_that_make_it_a_pool_that_connects()
    {
        await using var process = ConnectedPoolProcess.Start(new Dictionary<string, string>(), addFilesDirectory: false);

        var exitCode = await process.ExitCodeAsync();

        exitCode.Should().Be(2);
        process.ErrorText.Should().Contain(PoolConnectSettings.PoolIdVariable)
            .And.Contain(PoolConnectSettings.UrlVariable)
            .And.Contain(PoolConnectSettings.FilesDirectoryVariable)
            .And.Contain(PoolConnectSettings.TokenVariable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_argument_is_refused_with_exit_code_2_and_the_same_text_even_with_complete_settings(bool withSettings)
    {
        var root = Path.Combine(Path.GetTempPath(), "pool-args-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var marker = Path.Combine(root, "ready");
            await File.WriteAllTextAsync(marker, string.Empty);
            await using var gateway = await LoopbackPoolGateway.StartAsync();
            var variables = withSettings
                ? new Dictionary<string, string>(Variables(gateway)) { [PoolConnectSettings.ReadyFileVariable] = marker }
                : new Dictionary<string, string> { [PoolConnectSettings.ReadyFileVariable] = marker };
            await using var process = ConnectedPoolProcess.Start(variables, arguments: ["--pool", "default"]);

            var exitCode = await process.ExitCodeAsync();

            exitCode.Should().Be(2);
            process.ErrorText.Should().Contain(PoolConnectSettings.PoolIdVariable).And.Contain(PoolConnectSettings.TokenVariable);
            File.Exists(marker).Should().BeTrue("a refused start neither deletes nor writes the marker");
            gateway.HasPending.Should().BeFalse("a refused start never dials");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private Dictionary<string, string> Variables(LoopbackPoolGateway gateway) => new()
    {
        [PoolConnectSettings.PoolIdVariable] = "garage",
        [PoolConnectSettings.UrlVariable] = gateway.Address.ToString(),
        [PoolConnectSettings.TokenVariable] = token,
    };
}
