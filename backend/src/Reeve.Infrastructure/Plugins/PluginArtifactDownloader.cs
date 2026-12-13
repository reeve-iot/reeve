using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins.Providers;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Providers;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginArtifactDownloader(
    GitHubPluginProvider gitHubProvider,
    Providers.GitLabPluginProvider gitLabProvider,
    Reeve.Application.Repositories.IOciArtifactClient ociClient,
    IPluginArtifactStore artifactStore,
    PluginsOptions options,
    ILogger logger)
{
    internal const string Sha256Prefix = "sha256:";

    internal IPluginProvider ResolveProvider(PluginRepositoryProvider provider) => provider switch
    {
        PluginRepositoryProvider.GitHub => gitHubProvider,
        PluginRepositoryProvider.GitLab => gitLabProvider,
        _ => throw new PluginInstallFailedException("unsupported_provider", $"No IPluginProvider is wired for {provider}."),
    };

    internal static string RepoBaseUrl(PluginRepositoryProvider provider, string slug)
    {
        if (provider != PluginRepositoryProvider.GitLab)
            return $"https://github.com/{slug}";

        var trimmed = slug.Trim().Trim('/');
        var firstSlash = trimmed.IndexOf('/');
        var host = firstSlash > 0 ? trimmed[..firstSlash] : trimmed;
        var path = firstSlash > 0 ? trimmed[(firstSlash + 1)..] : string.Empty;
        return $"https://{host}/{path}";
    }

    internal static Reeve.Application.Repositories.RepositoryToken? TokenFor(PluginRepository repo, string? token)
        => string.IsNullOrWhiteSpace(token)
            ? null
            : new Reeve.Application.Repositories.RepositoryToken(RepoBaseUrl(repo.Provider, repo.Slug), token);

    internal static string CredentialAddress(PluginRepositoryProvider provider, string slug)
        => provider == PluginRepositoryProvider.Oci
           && Reeve.Application.Repositories.OciReference.TryParse($"{slug}:latest", out var oci)
            ? oci.Registry
            : RepoBaseUrl(provider, slug);

    internal static bool IsWasmModule(string path, out string reason)
    {
        reason = string.Empty;
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> header = stackalloc byte[8];
            var read = fs.ReadAtLeast(header, 8, throwOnEndOfStream: false);
            if (read < 8)
            {
                reason = "file is smaller than the 8-byte WASM preamble";
                return false;
            }

            if (header[0] != 0x00 || header[1] != 0x61 || header[2] != 0x73 || header[3] != 0x6D)
            {
                reason = "missing \\0asm magic header";
                return false;
            }
            if (header[4] != 0x01 || header[5] != 0x00 || header[6] != 0x00 || header[7] != 0x00)
            {
                reason = "unsupported WASM binary version";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    internal async Task PutInstalledArtifactAsync(
        PluginRepositoryRelease release, string targetPath, byte[]? ociLayerBlob, CancellationToken cancellationToken)
    {
        var content = ociLayerBlob ?? await File.ReadAllBytesAsync(targetPath, cancellationToken);
        await artifactStore.PutAsync(release.Sha256, content, cancellationToken);
    }

    internal async Task<byte[]> DownloadOciTarAndExtractAsync(
        string reference, string sha256Lower, string? token, string targetDir, string expectedEntryPath,
        IReadOnlyList<string>? buildEntries, CancellationToken cancellationToken)
    {
        var bareDigest = sha256Lower.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase) ? sha256Lower[Sha256Prefix.Length..] : sha256Lower;
        var layerDigest = Sha256Prefix + bareDigest;

        byte[] blob;
        try
        {
            blob = await ociClient.PullBlobAsync(reference, layerDigest, token, artifactStore.MaxArtifactBytes, cancellationToken);
        }
        catch (Reeve.Application.Repositories.OciBlobTooLargeException ex)
        {
            throw new PluginArtifactTooLargeException(bareDigest, ex.SizeBytes, ex.MaxBytes);
        }
        catch (Reeve.Application.Repositories.OciPullException ex)
        {
            throw new PluginInstallFailedException("oci_pull_failed", ex.Message);
        }

        bool foundEntrypoint;
        try
        {
            foundEntrypoint = buildEntries is null
                ? await OciTarExtractor.ExtractAsync(blob, targetDir, expectedEntryPath, options.MaxAssetSizeBytes, cancellationToken)
                : await OciTarExtractor.ExtractAsync(blob, targetDir, buildEntries, options.MaxAssetSizeBytes, cancellationToken);
        }
        catch (OciTarExtractionException ex)
        {
            throw new PluginInstallFailedException("invalid_artifact", ex.Message);
        }

        if (!foundEntrypoint)
            throw new PluginInstallFailedException("entrypoint_missing", buildEntries is null
                ? $"Artifact does not contain the declared entrypoint '{Path.GetFileName(expectedEntryPath)}'."
                : $"Artifact does not contain every declared build entry ({string.Join(", ", buildEntries)}).");

        return blob;
    }

    internal static PluginInstallFailedException? RefuseOversizedAsset(
        long totalBytes, long maxAssetSizeBytes, long maxArtifactBytes, string expectedSha256Lower)
    {
        if (totalBytes <= Math.Min(maxAssetSizeBytes, maxArtifactBytes))
            return null;

        return maxArtifactBytes < maxAssetSizeBytes
            ? new PluginArtifactTooLargeException(expectedSha256Lower, totalBytes, maxArtifactBytes)
            : new PluginInstallFailedException("asset_too_large", $"Asset exceeds cap of {maxAssetSizeBytes} bytes.");
    }

    internal async Task DownloadAndVerifyAsync(string url, string targetPath, string expectedSha256Lower, IPluginProvider provider, Reeve.Application.Repositories.RepositoryToken? token, CancellationToken cancellationToken)
    {
        await using var network = await provider.DownloadAssetAsync(url, token, cancellationToken);
        await using var file = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var storeCap = artifactStore.MaxArtifactBytes;

        var buffer = new byte[64 * 1024];
        long total = 0;
        try
        {
            int read;
            while ((read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                total += read;
                if (RefuseOversizedAsset(total, options.MaxAssetSizeBytes, storeCap, expectedSha256Lower) is { } refusal)
                    throw refusal;

                hasher.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            await file.FlushAsync(cancellationToken);
        }
        catch
        {
            PluginInstalledArtifacts.TryClose(file, logger);
            PluginInstalledArtifacts.TryDelete(targetPath, logger);
            throw;
        }

        var actual = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256Lower, StringComparison.Ordinal))
        {
            PluginInstalledArtifacts.TryClose(file, logger);
            PluginInstalledArtifacts.TryDelete(targetPath, logger);
            throw new PluginInstallFailedException("sha256_mismatch", $"DLL sha256 mismatch: expected {expectedSha256Lower}, actual {actual}.");
        }
    }
}
