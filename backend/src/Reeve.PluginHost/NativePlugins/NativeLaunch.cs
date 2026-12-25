using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Python;
using Reeve.PluginPackaging;

namespace Reeve.PluginHost.NativePlugins;

internal sealed partial class NativeLaunch(NativeProcess process, Stream stream, string privateDirectory, ILogger logger) : IAsyncDisposable
{
    private const string SocketName = "pool";
    private const int SocketLevel = 1;
    private const int PeerCredentials = 17;

    public NativeProcess Process => process;

    public Stream Stream => stream;

    public static async Task<NativeLaunch> StartAsync(NativePluginSettings settings, string homes, NativeStarter starter, NativePluginFile file, string buildDirectory, TimeProvider clock, ILogger logger, CancellationToken cancellationToken)
    {
        var python = await PluginPython.HomeForAsync(file, settings, cancellationToken).ConfigureAwait(false);
        var privateDirectory = Path.Combine(homes, Path.GetRandomFileName());
        PoolFileDirectory.CreateForOwner(privateDirectory);
        NativeProcess? process = null;
        try
        {
            var path = Path.Combine(privateDirectory, SocketName);
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            var program = Path.Combine(buildDirectory, file.Executable);
            MakeExecutable(program);
            var command = new NativeCommand(settings.Launcher, privateDirectory, buildDirectory, settings.Directory, settings.MemoryLimitBytes, EnvironmentOf(path, python), program, []);
            process = NativeProcess.Start(starter, command, file.PluginTypeId, clock, logger);
            var stream = new NetworkStream(await AcceptAsync(listener, process, logger, cancellationToken).ConfigureAwait(false), ownsSocket: true);
            File.Delete(path);
            return new NativeLaunch(process, stream, privateDirectory, logger);
        }
        catch
        {
            await EndAsync(process, privateDirectory, logger).ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stream.DisposeAsync().ConfigureAwait(false);
        await EndAsync(process, privateDirectory, logger).ConfigureAwait(false);
    }

    private static async Task EndAsync(NativeProcess? process, string privateDirectory, ILogger logger)
    {
        if (process is not null)
        {
            await process.KillAsync().ConfigureAwait(false);
        }

        try
        {
            PoolFileDirectory.Delete(privateDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(logger, privateDirectory, exception.Message);
        }
    }

    private static async Task<Socket> AcceptAsync(Socket listener, NativeProcess process, ILogger logger, CancellationToken cancellationToken)
    {
        using var accepting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            var accept = listener.AcceptAsync(accepting.Token).AsTask();
            if (await Task.WhenAny(accept, process.Exited).ConfigureAwait(false) == process.Exited)
            {
                await accepting.CancelAsync().ConfigureAwait(false);
                throw new PoolCallException(PluginCallCodes.AssemblyNotLoadable, (await process.Exited.ConfigureAwait(false)).Text);
            }

            var connection = await accept.ConfigureAwait(false);
            var peer = PeerOf(connection);
            if (peer == process.Id)
            {
                return connection;
            }

            LogStranger(logger, peer);
            connection.Dispose();
        }
    }

    private static int PeerOf(Socket connection)
    {
        Span<byte> credentials = stackalloc byte[3 * sizeof(int)];
        connection.GetRawSocketOption(SocketLevel, PeerCredentials, credentials);
        return MemoryMarshal.Read<int>(credentials);
    }

    private static void MakeExecutable(string program)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(program, File.GetUnixFileMode(program) | UnixFileMode.UserExecute);
        }
    }

    private static Dictionary<string, string> EnvironmentOf(string socket, string? python)
    {
        var environment = new Dictionary<string, string> { [LinkTargets.SocketVariable] = socket };
        if (python is not null)
        {
            environment[PythonRuntime.HomeVariable] = python;
        }

        foreach (var name in new[] { "TZ", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The connection for a native plugin was taken by another process ({Process}), which was turned away.")]
    private static partial void LogStranger(ILogger logger, int process);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The directory {Directory} of a native plugin that has ended could not be deleted: {Reason}")]
    private static partial void LogNotDeleted(ILogger logger, string directory, string reason);
}
