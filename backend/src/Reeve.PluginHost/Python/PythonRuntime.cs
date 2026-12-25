using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Python;

namespace Reeve.PluginHost.Python;

internal sealed class PythonInstallException(string message, Exception? innerException = null) : Exception(message, innerException);

internal sealed record PythonInstallation(Version Version, string Home);

internal sealed record PythonLimits(long List, long Archive, long Unpacked)
{
    public static PythonLimits Default { get; } = new(1 << 20, 100 << 20, 500 << 20);
}

internal sealed partial class PythonRuntime : IAsyncDisposable
{
    public const string ChoiceVariable = "REEVE_POOL_PYTHON";
    public const string SourceVariable = "REEVE_POOL_PYTHON_SOURCE";
    public const string HomeVariable = "REEVE_PYTHON_HOME";

    public static readonly TimeSpan JoinPatience = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan ListPatience = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan InstallPatience = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan PluginPatience = TimeSpan.FromSeconds(10);

    private const string TopDirectory = "python";
    private const int BufferSize = 81920;

    private readonly Lock gate = new();
    private readonly PythonChoice choice;
    private readonly PythonSource source;
    private readonly PythonFolder folder;
    private readonly PythonLimits limits;
    private readonly TimeProvider clock;
    private readonly ILogger logger;
    private readonly Func<HttpMessageHandler> network;
    private readonly CancellationTokenSource ending;
    private readonly CancellationToken stopped;
    private Task<PythonInstallation>? installation;
    private volatile string? lastFailure;

    public PythonRuntime(PythonChoice choice, PythonSource source, PythonFolder folder, PythonLimits limits, TimeProvider clock, ILogger logger, Func<HttpMessageHandler> network, CancellationToken stop)
    {
        this.choice = choice;
        this.source = source;
        this.folder = folder;
        this.limits = limits;
        this.clock = clock;
        this.logger = logger;
        this.network = network;
        ending = CancellationTokenSource.CreateLinkedTokenSource(stop);
        stopped = ending.Token;
    }

    public static PythonRuntime? Of(PythonSettings settings, TimeProvider clock, ILogger logger, CancellationToken stop) =>
        settings.Choice is { } choice
            ? new PythonRuntime(choice, settings.Source, new PythonFolder(settings.Folder, logger), PythonLimits.Default, clock, logger, static () => new SocketsHttpHandler(), stop)
            : null;

    public Task<PythonInstallation> InstallationAsync()
    {
        lock (gate)
        {
            if (installation is null || installation.IsFaulted)
            {
                installation = Task.Run(InstallAsync, stopped);
            }

            return installation;
        }
    }

    public async Task PrepareAsync()
    {
        var patience = folder.Newest(choice) is null ? JoinPatience : Timeout.InfiniteTimeSpan;
        try
        {
            await InstallationAsync().WaitAsync(patience, clock, stopped).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogStillInstalling(logger, choice, JoinPatience.TotalSeconds);
        }
        catch (PythonInstallException)
        {
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested)
        {
        }
    }

    public async Task<PythonInstallation> ForPluginAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await InstallationAsync().WaitAsync(PluginPatience, clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            var before = lastFailure is { } reason ? $" The try before this one failed. {reason}" : "";
            throw new PythonInstallException($"The pool is still installing {choice}. The plugin can start when that is done.{before}", exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ending.CancelAsync().ConfigureAwait(false);
        Task? last;
        lock (gate)
        {
            last = installation;
        }

        if (last is not null)
        {
            await last.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        ending.Dispose();
    }

    private async Task<PythonInstallation> InstallAsync()
    {
        var present = folder.Newest(choice);
        folder.KeepOnly(present);
        var started = clock.GetTimestamp();
        try
        {
            var newest = await FindAsync().ConfigureAwait(false);
            if (newest.Build != present)
            {
                await InstallAsync(newest, present is null ? InstallPatience : JoinPatience - clock.GetElapsedTime(started)).ConfigureAwait(false);
                if (present is not null)
                {
                    folder.Delete(folder.HomeOf(present));
                }
            }

            var installed = InstallationOf(newest.Build);
            LogInstalled(logger, installed.Version, installed.Home);
            return installed;
        }
        catch (PythonInstallException exception) when (present is not null)
        {
            LogNotRenewed(logger, present.Version, exception.Message);
            return InstallationOf(present);
        }
        catch (PythonInstallException exception)
        {
            lastFailure = exception.Message;
            LogNotInstalled(logger, exception.Message);
            throw;
        }
    }

    private Task InstallAsync(PythonArchive newest, TimeSpan patience)
    {
        var address = source.AddressOf(newest);
        return WithinAsync(patience, $"Python {newest.Build.Version} cannot be installed from {address}", async token =>
        {
            var work = folder.NewWorkDirectory();
            try
            {
                Directory.CreateDirectory(work);
                var archive = Path.Combine(work, "archive");
                await DownloadAsync(address, newest.Sha256, archive, token).ConfigureAwait(false);
                await UnpackAsync(archive, work, token).ConfigureAwait(false);
                Directory.Move(Path.Combine(work, TopDirectory), folder.HomeOf(newest.Build));
            }
            finally
            {
                folder.Delete(work);
            }
        });
    }

    private PythonInstallation InstallationOf(PythonBuild build) => new(build.Version, folder.HomeOf(build));

    private async Task<PythonArchive> FindAsync()
    {
        var list = string.Empty;
        await WithinAsync(ListPatience, $"The newest build of {choice} cannot be found in {source.List}", async token =>
        {
            using var http = new HttpClient(network()) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = limits.List };
            list = await http.GetStringAsync(source.List, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return PythonArchive.Newest(list, choice) ?? throw new PythonInstallException(NotListed());
    }

    private string NotListed() =>
        source.Mirror is null && choice.Minor is not null
            ? $"{choice} is no longer built: {source.List} has none for {PythonArchive.Machine}. Choose a newer version in the settings of the pool."
            : $"{source.List} has no build of {choice} for {PythonArchive.Machine}.";

    private async Task DownloadAsync(Uri address, string expected, string path, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(network()) { Timeout = Timeout.InfiniteTimeSpan };
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var content = new LimitedStream(await http.GetStreamAsync(address, cancellationToken).ConfigureAwait(false), limits.Archive, $"the archive is larger than {limits.Archive >> 20} MiB");
        await using var file = File.Create(path);
        var buffer = new byte[BufferSize];
        while (await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is > 0 and var read)
        {
            sha256.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        var hash = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (hash != expected)
        {
            throw new InvalidDataException($"the archive has the SHA-256 {hash} instead of {expected}");
        }
    }

    private async Task UnpackAsync(string archive, string directory, CancellationToken cancellationToken)
    {
        await using var content = new LimitedStream(new GZipStream(File.OpenRead(archive), CompressionMode.Decompress), limits.Unpacked, $"the archive unpacks to more than {limits.Unpacked >> 20} MiB");
        await TarFile.ExtractToDirectoryAsync(content, directory, overwriteFiles: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task WithinAsync(TimeSpan patience, string failure, Func<CancellationToken, Task> step)
    {
        using var limit = new CancellationTokenSource(patience, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, stopped);
        try
        {
            await step(either.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            stopped.ThrowIfCancellationRequested();
            var reason = limit.IsCancellationRequested ? $"it took longer than {patience.TotalSeconds:0} seconds" : exception.Message;
            throw new PythonInstallException($"{failure}: {reason}", exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Python {Version} is ready in {Home}.")]
    private static partial void LogInstalled(ILogger logger, Version version, string home);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool keeps the Python {Version} it already has. {Reason}")]
    private static partial void LogNotRenewed(ILogger logger, Version version, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Choice} is not installed after {Seconds} s. The pool starts without it and goes on installing it. Its Python plugins cannot start before that is done.")]
    private static partial void LogStillInstalling(ILogger logger, PythonChoice choice, double seconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "The pool runs without Python. Its Python plugins do not start until an installation succeeds, and each of their starts tries again. {Reason}")]
    private static partial void LogNotInstalled(ILogger logger, string reason);
}
