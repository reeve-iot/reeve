using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Files;

internal sealed class PoolPluginFiles(PoolFileDirectory? directory, IPoolCaller caller, TimeProvider timeProvider, ILogger logger) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, Task<FetchedBuild>> builds = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource sessionEnd = new();
    private int waiting;
    private bool disposed;

    internal Action<int>? CallerWaiting { get; set; }

    public async ValueTask<FetchedBuild> EnsureAsync(string pluginTypeId, string digest, CancellationToken cancellationToken)
    {
        if (directory is null)
        {
            throw PoolFileFailures.NoDirectory();
        }

        var key = $"{digest}/{pluginTypeId}";
        Task<FetchedBuild> fetch;
        lock (gate)
        {
            if (disposed)
            {
                throw PoolFileFailures.FetchFailed(pluginTypeId, PoolFileFailures.Reason(new OperationCanceledException()));
            }

            if (!builds.TryGetValue(key, out fetch!))
            {
                Task<FetchedBuild>? started = null;
                started = InstanceLoops.Unflowed(() => Task.Run(() => FetchAndForgetFailureAsync(key, pluginTypeId, digest, () => started!), CancellationToken.None));
                fetch = started;
                builds[key] = fetch;
            }
        }

        CallerWaiting?.Invoke(Interlocked.Increment(ref waiting));
        try
        {
            return await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref waiting);
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Task<FetchedBuild>> running;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            running = builds.Values.ToList();
        }

        await sessionEnd.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(running.Select(Settled)).ConfigureAwait(false);
        sessionEnd.Dispose();
    }

    private static async Task Settled(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is PoolCallException or OperationCanceledException)
        {
        }
    }

    private async Task<FetchedBuild> FetchAndForgetFailureAsync(string key, string pluginTypeId, string digest, Func<Task<FetchedBuild>> self)
    {
        try
        {
            return await FetchAsync(pluginTypeId, digest).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var failure = exception as PoolCallException ?? PoolFileFailures.FetchFailed(pluginTypeId, PoolFileFailures.Reason(exception));
            PoolFileLogs.Failed(logger, pluginTypeId, failure.Message);
            Forget(key, self);
            if (ReferenceEquals(failure, exception))
            {
                throw;
            }

            throw failure;
        }
    }

    private void Forget(string key, Func<Task<FetchedBuild>> fetch)
    {
        lock (gate)
        {
            if (builds.TryGetValue(key, out var current) && current == fetch())
            {
                builds.Remove(key);
            }
        }
    }

    private async Task<FetchedBuild> FetchAsync(string pluginTypeId, string digest)
    {
        var started = timeProvider.GetTimestamp();
        var token = sessionEnd.Token;
        var list = await CallAsync(pluginTypeId, PluginFilesTargets.List, new PluginFilesListRequest(pluginTypeId, digest), PoolPluginJson.Default.PluginFilesListRequest, PoolPluginJson.Default.PluginFilesListResponse, token).ConfigureAwait(false);
        var files = ValidList(pluginTypeId, directory!.Path, list.Files);
        var name = Guid.NewGuid().ToString("N");
        var partial = Path.Combine(directory.Path, name + ".partial");
        try
        {
            Directory.CreateDirectory(partial);
            foreach (var file in files)
            {
                await FetchFileAsync(pluginTypeId, digest, partial, file, token).ConfigureAwait(false);
            }

            var final = Path.Combine(directory.Path, name);
            Directory.Move(partial, final);
            PoolFileLogs.Fetched(logger, pluginTypeId, name, files.Count, files.Sum(file => file.Size), (long)timeProvider.GetElapsedTime(started).TotalMilliseconds);
            return new FetchedBuild(pluginTypeId, final, files, logger);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw PoolFileFailures.FetchFailed(pluginTypeId, PoolFileFailures.Reason(exception));
        }
        finally
        {
            RemovePartial(partial);
        }
    }

    private async Task FetchFileAsync(string pluginTypeId, string digest, string partial, PluginFileEntry file, CancellationToken cancellationToken)
    {
        var target = Path.Combine(partial, file.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        long offset = 0;
        while (true)
        {
            var chunk = await CallAsync(pluginTypeId, PluginFilesTargets.Read, new PluginFileReadRequest(pluginTypeId, digest, file.Path, offset), PoolPluginJson.Default.PluginFileReadRequest, PoolPluginJson.Default.PluginFileChunk, cancellationToken).ConfigureAwait(false);
            if ((chunk.Data.Length == 0 && !chunk.End) || offset + chunk.Data.Length > file.Size)
            {
                throw PoolFileFailures.FetchedFileDiffers(pluginTypeId, file.Path);
            }

            await output.WriteAsync(chunk.Data, cancellationToken).ConfigureAwait(false);
            hash.AppendData(chunk.Data);
            offset += chunk.Data.Length;
            if (chunk.End)
            {
                break;
            }
        }

        if (offset != file.Size || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw PoolFileFailures.FetchedFileDiffers(pluginTypeId, file.Path);
        }
    }

    private async Task<TResponse> CallAsync<TRequest, TResponse>(
        string pluginTypeId,
        string target,
        TRequest request,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestInfo,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            return await caller.CallAsync(target, request, requestInfo, responseInfo, new PoolCallOptions(Deadline: PoolDeadlines.Call), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is PoolCallException or OperationCanceledException)
        {
            throw PoolFileFailures.FetchFailed(pluginTypeId, PoolFileFailures.Reason(exception));
        }
    }

    private static IReadOnlyList<PluginFileEntry> ValidList(string pluginTypeId, string root, IReadOnlyList<PluginFileEntry> files)
    {
        if (files.Count == 0)
        {
            throw PoolFileFailures.ListRefused(pluginTypeId, "it lists no file.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            if (!IsAcceptedPath(file.Path, root))
            {
                throw PoolFileFailures.PathNotAccepted(pluginTypeId, index + 1);
            }

            if (file.Size < 0)
            {
                throw PoolFileFailures.ListRefused(pluginTypeId, $"the file '{file.Path}' has a negative size.");
            }

            if (!seen.Add(file.Path))
            {
                throw PoolFileFailures.ListRefused(pluginTypeId, $"the file '{file.Path}' is listed twice.");
            }
        }

        return files;
    }

    private static bool IsAcceptedPath(string path, string root) =>
        path.Length is > 0 and <= PluginFilesLimits.MaxPathChars
        && !path.Any(character => character == '\\' || char.IsControl(character))
        && path.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..")
        && Path.GetFullPath(Path.Combine(root, path)).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static void RemovePartial(string partial)
    {
        try
        {
            if (Directory.Exists(partial))
            {
                Directory.Delete(partial, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
