using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins;

public sealed class InstalledPluginManifestCache
{
    private static readonly TimeSpan DirectorySettleWindow = TimeSpan.FromSeconds(2);

    private readonly System.Threading.Lock gate = new();
    private readonly Dictionary<string, RootSnapshot> roots = new(StringComparer.Ordinal);
    private readonly Func<string, InstalledPluginManifest?> read;
    private readonly Func<string, ScanResult> scan;
    private readonly TimeProvider time;
    private readonly TimeSpan settleWindow;
    private readonly Microsoft.Extensions.Logging.ILogger<InstalledPluginManifestCache> logger;
    private readonly HashSet<string> failingPaths = new(StringComparer.Ordinal);
    private readonly Func<string, IEnumerable<string>>? listManifests;

    public InstalledPluginManifestCache(Microsoft.Extensions.Logging.ILogger<InstalledPluginManifestCache>? logger = null)
        : this(InstalledPluginManifest.TryRead, null, TimeProvider.System, DirectorySettleWindow, logger)
    {
    }

    internal InstalledPluginManifestCache(
        Func<string, InstalledPluginManifest?> read,
        TimeProvider time)
        : this(read, null, time, DirectorySettleWindow, null)
    {
    }

    internal InstalledPluginManifestCache(
        Func<string, InstalledPluginManifest?> read,
        Func<string, ScanResult> scan,
        TimeProvider time,
        TimeSpan? settleWindow = null)
        : this(read, scan, time, settleWindow, null)
    {
    }

    internal InstalledPluginManifestCache(
        Func<string, InstalledPluginManifest?> read,
        Func<string, ScanResult>? scan,
        TimeProvider time,
        TimeSpan? settleWindow,
        Microsoft.Extensions.Logging.ILogger<InstalledPluginManifestCache>? logger,
        Func<string, IEnumerable<string>>? listManifests = null)
    {
        this.read = read;
        this.scan = scan ?? WalkLogged;
        this.time = time;
        this.settleWindow = settleWindow ?? DirectorySettleWindow;
        this.logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<InstalledPluginManifestCache>.Instance;
        this.listManifests = listManifests;
    }

    private ScanResult WalkLogged(string path) => Walk(path, null, onFailure: (failedPath, exception) =>
    {
        if (failingPaths.Add(failedPath))
            logger.LogWarning(exception, "Could not scan installed plugin directory {Directory}; it will be retried", failedPath);
    }, onStatSuccess: path => failingPaths.Remove(path), retainFailures: failingPaths, listManifests: listManifests);

    public void Invalidate()
    {
        lock (gate)
            roots.Clear();
    }

    public IReadOnlyList<InstalledPluginManifest> ScanInstallRoot(
        string root, Action<string>? onInvalidManifest = null)
    {
        if (!Directory.Exists(root))
        {
            lock (gate)
                roots.Remove(RootKey(root));
            return [];
        }

        lock (gate)
        {
            var snapshot = CurrentSnapshot(root);

            var result = new List<InstalledPluginManifest>();
            foreach (var path in snapshot.ManifestPaths)
                CollectManifest(snapshot, path, onInvalidManifest, result);

            return Array.AsReadOnly(result.ToArray());
        }
    }

    private RootSnapshot CurrentSnapshot(string root)
    {
        var key = RootKey(root);
        roots.TryGetValue(key, out var snapshot);
        if (snapshot is null || !snapshot.Settled || DirectoriesChanged(snapshot))
        {
            var started = time.GetTimestamp();
            var walked = scan(root);
            snapshot = BuildSnapshot(walked, snapshot, started, time.GetTimestamp());
            roots[key] = snapshot;
        }

        return snapshot;
    }

    private void CollectManifest(
        RootSnapshot snapshot, string path, Action<string>? onInvalidManifest, List<InstalledPluginManifest> result)
    {
        var file = new FileInfo(path);
        try
        {
            var length = file.Length;
            var lastWrite = file.LastWriteTimeUtc;
            if (!snapshot.Files.TryGetValue(path, out var entry)
                || entry.Length != length || entry.LastWriteUtc != lastWrite)
            {
                var manifest = read(file.DirectoryName!);
                entry = new FileEntry(length, lastWrite, manifest);
                snapshot.Files[path] = entry;
            }

            if (entry.Manifest is null)
                onInvalidManifest?.Invoke(path);
            else
                result.Add(entry.Manifest);
        }
        catch (IOException)
        {
            var manifest = read(file.DirectoryName!);
            if (manifest is null)
                onInvalidManifest?.Invoke(path);
            else
                result.Add(manifest);
            snapshot.Files.Remove(path);
        }
        catch (UnauthorizedAccessException)
        {
            onInvalidManifest?.Invoke(path);
            snapshot.Files.Remove(path);
        }
    }

    private static string RootKey(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return root;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)); }
        catch (ArgumentException) { return root; }
    }

    private static bool DirectoriesChanged(RootSnapshot snapshot)
    {
        foreach (var (path, oldStamp) in snapshot.Directories)
        {
            try
            {
                var current = Directory.GetLastWriteTimeUtc(path);
                if (current != oldStamp)
                    return true;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    private RootSnapshot BuildSnapshot(ScanResult walked, RootSnapshot? previous, long started, long finished)
    {
        var directories = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var directory in walked.Directories)
            directories[directory.Path] = directory.LastWriteUtc;

        var held = previous is not null && SameStamps(previous.Directories, directories);
        var observedSince = held ? previous!.ObservedSince : finished;
        var heldFor = held ? time.GetElapsedTime(observedSince, started) : TimeSpan.Zero;

        var files = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        if (previous is not null)
        {
            foreach (var path in walked.ManifestPaths)
            {
                if (previous.Files.TryGetValue(path, out var entry))
                    files[path] = entry;
            }
        }

        return new RootSnapshot(directories, walked.ManifestPaths, files, observedSince, heldFor >= settleWindow);
    }

    private static bool SameStamps(Dictionary<string, DateTime> before, Dictionary<string, DateTime> after)
    {
        if (before.Count != after.Count)
            return false;
        foreach (var (path, stamp) in before)
        {
            if (!after.TryGetValue(path, out var other) || other != stamp)
                return false;
        }
        return true;
    }

    private static readonly DateTime UnreadableStamp = DateTime.MinValue;

    internal static ScanResult Walk(string root, Action<string>? afterListing, Func<string, DateTime>? stat = null,
        Action<string, Exception>? onFailure = null, Action<string>? onStatSuccess = null,
        HashSet<string>? retainFailures = null, Func<string, IEnumerable<string>>? listManifests = null,
        Func<string, IEnumerable<string>>? listChildren = null)
    {
        stat ??= Directory.GetLastWriteTimeUtc;
        var directories = new List<DirectoryStamp>();
        var manifests = new List<string>();
        var pending = new Stack<string>();
        var visitedFailures = new HashSet<string>(StringComparer.Ordinal);
        var files = new EnumerationOptions { AttributesToSkip = 0 };
        var children = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        listManifests ??= directory => Directory.EnumerateFiles(directory, InstalledPluginManifest.FileName, files);
        listChildren ??= directory => Directory.EnumerateDirectories(directory, "*", children)
            .Where(child => !PluginLayerStaging.IsStaging(root, child));
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            DateTime stamp;
            try
            {
                stamp = stat(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                directories.Add(new DirectoryStamp(directory, UnreadableStamp));
                visitedFailures.Add(directory);
                onFailure?.Invoke(directory, exception);
                continue;
            }

            if (stamp == MissingStamp)
            {
                onStatSuccess?.Invoke(directory);
                continue;
            }

            directories.Add(new DirectoryStamp(directory, stamp));
            try
            {
                var listedManifests = listManifests(directory).ToArray();
                var listedChildren = listChildren(directory).ToArray();
                manifests.AddRange(listedManifests);
                foreach (var child in listedChildren)
                    pending.Push(child);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                directories[^1] = new DirectoryStamp(directory, UnreadableStamp);
                visitedFailures.Add(directory);
                onFailure?.Invoke(directory, exception);
            }
            if (!visitedFailures.Contains(directory))
                onStatSuccess?.Invoke(directory);
            afterListing?.Invoke(directory);
        }
        if (retainFailures is not null)
            retainFailures.IntersectWith(visitedFailures);
        return new ScanResult(directories, InstalledPluginManifest.WithoutNested(manifests));
    }

    private static readonly DateTime MissingStamp = DateTime.FromFileTimeUtc(0);

    internal readonly record struct DirectoryStamp(string Path, DateTime LastWriteUtc);
    internal sealed record ScanResult(IReadOnlyList<DirectoryStamp> Directories, IReadOnlyList<string> ManifestPaths);
    private sealed record FileEntry(long Length, DateTime LastWriteUtc, InstalledPluginManifest? Manifest);
    private sealed record RootSnapshot(
        Dictionary<string, DateTime> Directories,
        IReadOnlyList<string> ManifestPaths,
        Dictionary<string, FileEntry> Files,
        long ObservedSince,
        bool Settled);
}
