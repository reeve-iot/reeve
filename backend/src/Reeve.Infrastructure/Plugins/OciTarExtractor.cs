using System.Buffers;
using System.Formats.Tar;
using System.IO.Compression;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

public static class OciTarExtractor
{
    private const int CopyBufferSize = 81920;

    public static async Task<bool> ExtractAsync(
        byte[] tarBytes, string targetDir, string expectedEntryPath, long maxBytes, CancellationToken cancellationToken = default)
    {
        await using var archive = new MemoryStream(tarBytes, writable: false);
        return await ExtractAsync(archive, targetDir, expectedEntryPath, maxBytes, cancellationToken);
    }

    public static async Task<bool> ExtractAsync(
        Stream archive, string targetDir, string expectedEntryPath, long maxBytes, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetDir) || string.IsNullOrWhiteSpace(expectedEntryPath))
            throw new OciTarExtractionException("The extraction target and declared entry path must be non-empty.");
        var fullDir = Path.GetFullPath(targetDir);
        var relativeEntryPath = Path.GetRelativePath(fullDir, Path.GetFullPath(expectedEntryPath)).Replace('\\', '/');
        if (relativeEntryPath == ".." || relativeEntryPath.StartsWith("../", StringComparison.Ordinal))
            throw new OciTarExtractionException("The declared entry path escapes the extraction root.");
        var found = await ExtractCoreAsync(archive, fullDir, entryName =>
            string.Equals(entryName, relativeEntryPath, StringComparison.Ordinal)
            || (!relativeEntryPath.Contains('/', StringComparison.Ordinal)
                && string.Equals(Path.GetFileName(entryName), relativeEntryPath, StringComparison.Ordinal)),
            maxBytes, cancellationToken);
        return found.Count > 0 || File.Exists(Path.GetFullPath(expectedEntryPath));
    }

    public static async Task<bool> ExtractAsync(
        byte[] tarBytes, string targetDir, IReadOnlyList<string> requiredEntries, long maxBytes, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetDir) || requiredEntries.Count == 0)
            throw new OciTarExtractionException("The extraction target and the builds' entries must be non-empty.");
        var fullDir = Path.GetFullPath(targetDir);
        var required = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in requiredEntries)
        {
            var relative = Path.GetRelativePath(fullDir, Path.GetFullPath(Path.Combine(fullDir, entry))).Replace('\\', '/');
            if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
                throw new OciTarExtractionException($"The build entry '{entry}' escapes the extraction root.");
            required.Add(relative);
        }
        await using var archive = new MemoryStream(tarBytes, writable: false);
        var found = await ExtractCoreAsync(archive, fullDir, required.Contains, maxBytes, cancellationToken);
        return required.All(found.Contains);
    }

    private static async Task<HashSet<string>> ExtractCoreAsync(
        Stream archive, string fullDir, Func<string, bool> isWanted, long maxBytes, CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        await using var gzip = await DecompressorForAsync(archive, cancellationToken);

        Directory.CreateDirectory(fullDir);
        long total = 0;

        using var reader = new TarReader((Stream?)gzip ?? archive, leaveOpen: true);
        while (await reader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
        {
            var (extractedName, newTotal) = await ExtractEntryAsync(entry, fullDir, total, maxBytes, cancellationToken);
            total = newTotal;
            if (extractedName is not null && isWanted(extractedName))
                found.Add(extractedName);
        }

        return found;
    }

    private static async Task<GZipStream?> DecompressorForAsync(Stream archive, CancellationToken cancellationToken)
    {
        var start = archive.Position;
        var magic = new byte[2];
        var read = await archive.ReadAtLeastAsync(magic, magic.Length, throwOnEndOfStream: false, cancellationToken);
        archive.Position = start;
        return read == magic.Length && magic[0] == 0x1f && magic[1] == 0x8b
            ? new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true)
            : null;
    }

    private static async Task<(string? EntryName, long Total)> ExtractEntryAsync(
        TarEntry entry, string fullDir, long total, long maxBytes, CancellationToken cancellationToken)
    {
        if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            return (null, total);

        var entryName = entry.Name.Replace('\\', '/').TrimStart('/');

        if (PluginReleaseFiles.IsDebugSymbols(entryName))
            return (null, total);

        var destPath = Path.GetFullPath(Path.Combine(fullDir, entryName));
        if (!destPath.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !destPath.StartsWith(fullDir + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            throw new OciTarExtractionException($"Tar entry '{entry.Name}' escapes the extraction root.");

        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        DeleteExisting(destPath);
        await using (var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            total = await CopyBoundedAsync(entry.DataStream, fileStream, total, maxBytes, cancellationToken);

        return (entryName, total);
    }

    private static void DeleteExisting(string destPath)
    {
        if (File.Exists(destPath))
        {
            try { File.Delete(destPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task<IReadOnlyDictionary<string, byte[]>> ExtractToMemoryAsync(
        byte[] tarBytes, long maxBytes, CancellationToken cancellationToken = default)
    {
        await using var archive = new MemoryStream(tarBytes, writable: false);
        await using var gzip = await DecompressorForAsync(archive, cancellationToken);

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long total = 0;

        using var reader = new TarReader((Stream?)gzip ?? archive, leaveOpen: true);
        while (await reader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;

            var entryName = entry.Name.Replace('\\', '/').TrimStart('/');
            if (entryName.Length == 0 || entryName.Split('/').Any(seg => seg is "." or ".."))
                throw new OciTarExtractionException($"Tar entry '{entry.Name}' has an unsafe path.");

            using var ms = new MemoryStream();
            total = await CopyBoundedAsync(entry.DataStream, ms, total, maxBytes, cancellationToken);
            files[entryName] = ms.ToArray();
        }

        return files;
    }

    private static async Task<long> CopyBoundedAsync(
        Stream? source, Stream destination, long runningTotal, long maxBytes, CancellationToken cancellationToken)
    {
        if (source is null) return runningTotal;

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), cancellationToken)) > 0)
            {
                runningTotal += read;
                if (runningTotal > maxBytes)
                    throw new OciTarExtractionException($"Extracted artifact exceeds the cap of {maxBytes} bytes.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            return runningTotal;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

public sealed class OciTarExtractionException(string message) : Exception(message);
