using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Python;

internal sealed class PythonInstallException(string message, Exception? innerException = null) : Exception(message, innerException);

internal sealed record PythonInstallation(Version Version, string Home, string? NotRenewed);

internal sealed partial class PythonRuntime(PythonChoice choice, string folder, Func<HttpMessageHandler> network)
{
    public const string ChoiceVariable = "REEVE_POOL_PYTHON";
    public const string HomeVariable = "REEVE_PYTHON_HOME";
    public const string FolderName = "reeve-pool-python";
    public const string None = "none";

    private const string TopDirectory = "python";
    private const string WorkDirectory = "incoming";

    private static readonly TimeSpan ListPatience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InstallPatience = TimeSpan.FromMinutes(5);

    private readonly Lock gate = new();
    private Task<PythonInstallation>? installation;

    public PythonChoice Choice => choice;

    public static bool TryRead(Func<string, string?> lookup, string poolId, string filesBase, out PythonRuntime? python, [NotNullWhen(false)] out string? error)
    {
        python = null;
        error = null;
        if (lookup(ChoiceVariable) is not { } name || name == None)
        {
            return true;
        }

        if (PythonChoice.All.FirstOrDefault(choice => choice.Name == name) is not { } known)
        {
            error = $"{ChoiceVariable} must be {None} or a Python this pool can install: {string.Join(", ", PythonChoice.All.Select(static choice => choice.Name))}.";
            return false;
        }

        python = new PythonRuntime(known, Path.Combine(filesBase, FolderName, poolId), static () => new SocketsHttpHandler());
        return true;
    }

    public Task<PythonInstallation> InstallationAsync()
    {
        lock (gate)
        {
            if (installation is null || installation.IsFaulted || installation.IsCanceled)
            {
                installation = Task.Run(InstallAsync);
            }

            return installation;
        }
    }

    public async Task PrepareAsync(ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var installed = await InstallationAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            LogInstalled(logger, installed.Version, installed.Home);
            if (installed.NotRenewed is { } reason)
            {
                LogNotRenewed(logger, installed.Version, reason);
            }
        }
        catch (PythonInstallException exception)
        {
            LogNotInstalled(logger, exception.Message);
        }
    }

    private async Task<PythonInstallation> InstallAsync()
    {
        var present = Present();
        try
        {
            var newest = await FindAsync().ConfigureAwait(false);
            if (present == newest.Build)
            {
                return new PythonInstallation(present.Version, HomeOf(present), null);
            }

            await InstallAsync(newest).ConfigureAwait(false);
            if (present is not null)
            {
                Directory.Delete(HomeOf(present), recursive: true);
            }

            return new PythonInstallation(newest.Build.Version, HomeOf(newest.Build), null);
        }
        catch (PythonInstallException exception) when (present is not null)
        {
            return new PythonInstallation(present.Version, HomeOf(present), exception.Message);
        }
    }

    private PythonBuild? Present() =>
        Directory.Exists(folder)
            ? Directory.EnumerateDirectories(folder)
                .Select(static path => PythonBuild.Parse(Path.GetFileName(path)))
                .OfType<PythonBuild>()
                .Where(build => choice.Accepts(build.Version))
                .MaxBy(static build => build.Version)
            : null;

    private string HomeOf(PythonBuild build) => Path.Combine(folder, build.Name);

    private async Task<PythonArchive> FindAsync()
    {
        using var patience = new CancellationTokenSource(ListPatience);
        try
        {
            using var http = new HttpClient(network()) { Timeout = Timeout.InfiniteTimeSpan };
            var list = await http.GetStringAsync(PythonArchive.List, patience.Token).ConfigureAwait(false);
            return PythonArchive.Newest(list, choice) ?? throw new InvalidDataException("the list has no such Python for this machine");
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            throw Failed($"The newest build of {choice} cannot be found in {PythonArchive.List}", exception, ListPatience);
        }
    }

    private async Task InstallAsync(PythonArchive newest)
    {
        var work = Path.Combine(folder, WorkDirectory);
        using var patience = new CancellationTokenSource(InstallPatience);
        try
        {
            DeleteWork(work);
            Directory.CreateDirectory(work);
            var archive = Path.Combine(work, "archive");
            await DownloadAsync(newest, archive, patience.Token).ConfigureAwait(false);
            await using (var packed = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress))
            {
                await TarFile.ExtractToDirectoryAsync(packed, work, overwriteFiles: false, patience.Token).ConfigureAwait(false);
            }

            Directory.Move(Path.Combine(work, TopDirectory), HomeOf(newest.Build));
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            throw Failed($"Python {newest.Build.Version} cannot be installed from {newest.Url}", exception, InstallPatience);
        }
        finally
        {
            DeleteWork(work);
        }
    }

    private static bool IsFailure(Exception exception) =>
        exception is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException;

    private static PythonInstallException Failed(string what, Exception exception, TimeSpan patience) =>
        new($"{what}: {(exception is OperationCanceledException ? $"it took longer than {patience.TotalSeconds:0} seconds" : exception.Message)}", exception);

    private static void DeleteWork(string work)
    {
        if (Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private async Task DownloadAsync(PythonArchive archive, string path, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(network()) { Timeout = Timeout.InfiniteTimeSpan };
        await using var file = File.Create(path);
        await using (var content = await http.GetStreamAsync(archive.Url, cancellationToken).ConfigureAwait(false))
        {
            await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        }

        file.Position = 0;
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        if (hash != archive.Sha256)
        {
            throw new InvalidDataException($"the archive has the SHA-256 {hash} instead of {archive.Sha256}");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Python {Version} is ready in {Home}.")]
    private static partial void LogInstalled(ILogger logger, Version version, string home);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool keeps the Python {Version} it already has. {Reason}")]
    private static partial void LogNotRenewed(ILogger logger, Version version, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The pool runs without Python. Its Python plugins do not start until an installation succeeds, and each of their starts tries again. {Reason}")]
    private static partial void LogNotInstalled(ILogger logger, string reason);
}
