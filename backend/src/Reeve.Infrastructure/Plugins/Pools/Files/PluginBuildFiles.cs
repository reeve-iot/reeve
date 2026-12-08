using System.Security.Cryptography;
using System.Text;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal static class PluginBuildFiles
{
    private static readonly string[] HostWrittenTopLevelFiles = ["reeve-plugin.json", ".artifact-sha256"];

    public static IReadOnlyList<PluginBuildFile> Of(string buildDirectory)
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

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
}
