using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.NativePlugins;

internal sealed partial class NativeLaunch(NativeProcess process, Stream stream, string privateDirectory, ILogger logger) : IAsyncDisposable
{
    private const string SocketName = "pool";

    public NativeProcess Process => process;

    public Stream Stream => stream;

    public static async Task<NativeLaunch> StartAsync(NativePluginSettings settings, NativeStarter starter, string pluginTypeId, string buildDirectory, string executable, TimeProvider clock, ILogger logger, CancellationToken cancellationToken)
    {
        var privateDirectory = Directory.CreateTempSubdirectory("reeve-native-").FullName;
        NativeProcess? process = null;
        try
        {
            var path = Path.Combine(privateDirectory, SocketName);
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            var program = Path.Combine(buildDirectory, executable);
            MakeExecutable(program);
            var command = new NativeCommand(settings.Launcher, privateDirectory, buildDirectory, settings.Directory, settings.MemoryLimitBytes, EnvironmentOf(path), program, []);
            process = NativeProcess.Start(starter, command, pluginTypeId, clock, logger);
            var stream = new NetworkStream(await AcceptAsync(listener, process, cancellationToken).ConfigureAwait(false), ownsSocket: true);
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
            Directory.Delete(privateDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(logger, privateDirectory, exception.Message);
        }
    }

    private static async Task<Socket> AcceptAsync(Socket listener, NativeProcess process, CancellationToken cancellationToken)
    {
        using var accepting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var accept = listener.AcceptAsync(accepting.Token).AsTask();
        if (await Task.WhenAny(accept, process.Exited).ConfigureAwait(false) == process.Exited)
        {
            await accepting.CancelAsync().ConfigureAwait(false);
            throw new PoolCallException(PluginCallCodes.AssemblyNotLoadable, (await process.Exited.ConfigureAwait(false)).Text);
        }

        return await accept.ConfigureAwait(false);
    }

    private static void MakeExecutable(string program)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(program, File.GetUnixFileMode(program) | UnixFileMode.UserExecute);
        }
    }

    private static Dictionary<string, string> EnvironmentOf(string socket)
    {
        var environment = new Dictionary<string, string> { [LinkTargets.SocketVariable] = socket };
        foreach (var name in new[] { "TZ", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The directory {Directory} of a native plugin that has ended could not be deleted: {Reason}")]
    private static partial void LogNotDeleted(ILogger logger, string directory, string reason);
}
