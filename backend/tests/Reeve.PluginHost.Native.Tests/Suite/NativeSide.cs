using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class NativeSide : Side
{
    private readonly DirectoryInfo directory = Directory.CreateDirectory(Path.Combine(NativeBuild.RunsDirectory, Guid.NewGuid().ToString("N")));
    private readonly StringBuilder errors = new();
    private readonly PoolLinkReceiver receiver;
    private Process? process;
    private FrameLink? link;
    private Task ended = Task.CompletedTask;

    private NativeSide() => receiver = new PoolLinkReceiver(Host.Linked, TimeProvider.System);

    public int ExitCode => process!.ExitCode;

    public string Errors
    {
        get
        {
            lock (errors)
            {
                return errors.ToString();
            }
        }
    }

    protected override string EntryPath => Path.Combine(directory.FullName, NativeBuild.PluginName);

    public static async Task<NativeSide> StartAsync(NativeBuild build, PluginTypeDescriptor? declared = null, string[]? omittedOperations = null)
    {
        var side = new NativeSide();
        try
        {
            await side.RunAsync(build, declared ?? TwinSide.Description, omittedOperations ?? []);
            return side;
        }
        catch
        {
            await side.DisposeAsync();
            throw;
        }
    }

    public override async Task<EnvelopeOutcome> SendAsync(string target, ReadOnlyMemory<byte> payload, IReadOnlyDictionary<string, string>? meta, CancellationToken cancellationToken) =>
        await link!.SendAsync(target, payload, new PoolCallOptions(), meta, cancellationToken);

    public override void Feed(FeedFrame frame) => link!.PostFeed(InstanceId, frame);

    public async Task EndAsync()
    {
        link!.Post(LinkTargets.Stop, ReadOnlyMemory<byte>.Empty);
        await WaitForExitAsync();
    }

    public async Task WaitForExitAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process!.WaitForExitAsync(limit.Token);
        await ended.WaitAsync(limit.Token);
    }

    public override async ValueTask DisposeAsync()
    {
        if (process is { HasExited: false })
        {
            process.Kill();
            await process.WaitForExitAsync();
        }

        link?.Dispose();
        await ended;
        receiver.Dispose();
        process?.Dispose();
        directory.Delete(recursive: true);
    }

    private async Task RunAsync(NativeBuild build, PluginTypeDescriptor declared, string[] omittedOperations)
    {
        File.CreateHardLink(EntryPath, build.PluginPath);
        new NativePluginFile(declared.PluginTypeId, "7.8.9", NativeBuild.PluginName, PluginDeclarations.Of(declared)).WriteTo(directory.FullName);
        using var sockets = new TemporaryDirectory();
        var path = Path.Combine(sockets.Path, "link");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var start = new ProcessStartInfo(EntryPath) { RedirectStandardError = true };
        start.Environment[LinkTargets.SocketVariable] = path;
        start.Environment["LD_LIBRARY_PATH"] = build.LibraryDirectory;
        start.Environment["SUITE_OMITTED_OPERATIONS"] = string.Join(',', omittedOperations);
        process = Process.Start(start)!;
        process.ErrorDataReceived += (_, line) =>
        {
            lock (errors)
            {
                errors.AppendLine(line.Data);
            }
        };
        process.BeginErrorReadLine();

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var exited = process.WaitForExitAsync(limit.Token);
        var accepting = listener.AcceptAsync(limit.Token).AsTask();
        if (await Task.WhenAny(accepting, exited) == exited)
        {
            await exited;
            throw new InvalidOperationException($"The plugin ended with {process.ExitCode} before it connected: {Errors}");
        }

        link = new FrameLink(new NetworkStream(await accepting, ownsSocket: true), receiver, TimeProvider.System, Host.CreateLogger("Reeve"));
        ended = link.RunAsync(CancellationToken.None);
        (await receiver.Hello.WaitAsync(limit.Token)).PluginTypeId.Should().Be(PluginTypeId);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("link-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
