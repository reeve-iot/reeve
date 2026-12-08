using System.Security.Cryptography;
using System.Text;

namespace Reeve.PluginPackaging;

/// <summary>
/// The canonical digest of every file in one native plugin build, the thing a build signature covers.
/// </summary>
/// <remarks>
/// The listing is one line per regular file below the build directory, in the format <c>sha256sum</c> prints:
/// <c>&lt;lowercase hex SHA-256&gt;  &lt;path relative to the build directory, '/' separated&gt;\n</c>, ordered by the
/// path's UTF-8 bytes. The digest is the lowercase hex SHA-256 of that listing, and the signed payload is
/// <see cref="PayloadPrefix"/> followed by the digest, UTF-8 encoded. Two files at the top of the build directory are left
/// out because the host writes them itself: <c>reeve-plugin.json</c> (it carries the signature) and
/// <c>.artifact-sha256</c>. Symbolic links, and paths containing a backslash or a line break, are refused, so the
/// listing is unambiguous and matches <c>find . -type f -printf '%P\0' | LC_ALL=C sort -z | xargs -0 sha256sum</c>.
/// Third-party assemblies and the native libraries of every runtime identifier are files of the build like any other:
/// the publisher's one signature covers all of them, whichever the host ends up loading.
/// </remarks>
public static class PluginBuildDigest
{
    public const string PayloadPrefix = "reeve-build-v1:";

    private static readonly string[] HostWrittenTopLevelFiles = ["reeve-plugin.json", ".artifact-sha256"];

    public static PluginBuildListing Compute(string buildDirectory, string entryFileName)
    {
        var files = Files(buildDirectory);
        var digest = DigestOf(files.Select(file =>
        {
            using var stream = File.OpenRead(file.FullPath);
            return (Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(), file.RelativePath);
        }));
        var entryOnly = files.Count == 1 && string.Equals(files[0].RelativePath, entryFileName, StringComparison.Ordinal);
        return new PluginBuildListing(digest, files.Count, entryOnly);
    }

    public static IReadOnlyList<PluginBuildFile> Files(string buildDirectory)
    {
        var root = Path.GetFullPath(buildDirectory);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
        };

        var files = new List<(string Relative, byte[] Utf8, string FullPath)>();
        foreach (var info in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options))
        {
            if (info.LinkTarget is not null)
                throw new PluginBuildDigestException($"The build holds a link, '{Relative(root, info.FullName)}'; a build is regular files only.");
            if (info is DirectoryInfo)
                continue;

            var relative = Relative(root, info.FullName);
            if (relative.Contains('\\') || relative.Contains('\n') || relative.Contains('\r'))
                throw new PluginBuildDigestException($"The build holds a file whose path cannot be listed unambiguously: '{relative}'.");
            if (!relative.Contains('/') && HostWrittenTopLevelFiles.Contains(relative, StringComparer.Ordinal))
                continue;

            files.Add((relative, Encoding.UTF8.GetBytes(relative), info.FullName));
        }

        files.Sort((a, b) => a.Utf8.AsSpan().SequenceCompareTo(b.Utf8));
        return files.Select(file => new PluginBuildFile(file.Relative, file.FullPath)).ToList();
    }

    public static string DigestOf(IEnumerable<(string Sha256, string RelativePath)> files)
    {
        var listing = new StringBuilder();
        foreach (var file in files)
            listing.Append(file.Sha256).Append("  ").Append(file.RelativePath).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(listing.ToString()))).ToLowerInvariant();
    }

    public static byte[] Payload(string digest) => Encoding.UTF8.GetBytes(PayloadPrefix + digest);

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
}

/// <param name="Digest">Lowercase hex SHA-256 of the canonical listing.</param>
/// <param name="FileCount">Number of files the listing covers.</param>
/// <param name="EntryOnly">The build is the entry assembly and nothing else, so a signature over the entry alone covers it.</param>
public sealed record PluginBuildListing(string Digest, int FileCount, bool EntryOnly);

public sealed record PluginBuildFile(string RelativePath, string FullPath);

public sealed class PluginBuildDigestException(string message) : Exception(message);
