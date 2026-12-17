using System.Security.Cryptography;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;

namespace Reeve.PluginHost.Tests.Files;

internal sealed class ScriptedPluginFiles
{
    private readonly object gate = new();
    private readonly Dictionary<string, Offered> offered = new(StringComparer.Ordinal);
    private int listCalls;
    private int readCalls;

    public int ListCalls => Volatile.Read(ref listCalls);

    public int ReadCalls => Volatile.Read(ref readCalls);

    public Func<PluginFileReadRequest, CancellationToken, Task>? BeforeRead { get; set; }

    public Func<PluginFileReadRequest, PluginFileChunk?>? ReadOverride { get; set; }

    public Exception? ListFailure { get; set; }

    public Exception? ReadFailure { get; set; }

    public static PluginFileEntry EntryOf(string path, byte[] content) =>
        new(path, content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));

    public void Offer(string pluginTypeId, string digest, params (string Path, byte[] Content)[] files) =>
        Offer(pluginTypeId, digest, files.Select(file => EntryOf(file.Path, file.Content)).ToList(), files);

    public void Offer(string pluginTypeId, string digest, IReadOnlyList<PluginFileEntry> entries, params (string Path, byte[] Content)[] contents)
    {
        lock (gate)
        {
            offered[KeyOf(pluginTypeId, digest)] = new Offered(entries, contents.ToDictionary(file => file.Path, file => file.Content, StringComparer.Ordinal));
        }
    }

    public void OfferFixtureBuild(string pluginTypeId, string digest)
    {
        var root = Path.GetDirectoryName(PoolFixtureAssemblies.PathOf("PluginForPool"))!;
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => (Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllBytes(file)))
            .ToArray();
        Offer(pluginTypeId, digest, files);
    }

    public (string Entry, string Digest) OfferBuildOf(string pluginTypeId, string assemblyPath)
    {
        var root = Path.GetDirectoryName(assemblyPath)!;
        var files = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Select(file => (Path: Path.GetFileName(file), Content: File.ReadAllBytes(file)))
            .OrderBy(file => file.Path, StringComparer.Ordinal)
            .ToArray();
        var listing = string.Join('\n', files.Select(file => $"{file.Path}:{Convert.ToHexStringLower(SHA256.HashData(file.Content))}"));
        var digest = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(listing)));
        Offer(pluginTypeId, digest, files);
        return (Path.GetFileName(assemblyPath), digest);
    }

    public ScopeGrant Prepared(ScopeGrant grant)
    {
        if (grant.FilesDigest is not null || !Path.IsPathRooted(grant.AssemblyPath) || !File.Exists(grant.AssemblyPath))
        {
            return grant;
        }

        var (entry, digest) = OfferBuildOf(grant.PluginTypeId, grant.AssemblyPath);
        return grant with { AssemblyPath = entry, FilesDigest = digest };
    }

    public void Register(IPoolHandlers session)
    {
        var json = PoolPluginJson.Default;
        session.Handle(PluginFilesTargets.List, json.PluginFilesListRequest, json.PluginFilesListResponse, (request, _, _) => ListAsync(request));
        session.Handle(PluginFilesTargets.Read, json.PluginFileReadRequest, json.PluginFileChunk, ReadAsync);
    }

    private Task<PluginFilesListResponse> ListAsync(PluginFilesListRequest request)
    {
        Interlocked.Increment(ref listCalls);
        if (ListFailure is { } failure)
        {
            return Task.FromException<PluginFilesListResponse>(failure);
        }

        return Task.FromResult(new PluginFilesListResponse(Find(request.PluginTypeId, request.Digest).Entries));
    }

    private async Task<PluginFileChunk> ReadAsync(PluginFileReadRequest request, PoolRequestContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref readCalls);
        if (BeforeRead is { } before)
        {
            await before(request, cancellationToken);
        }

        if (ReadFailure is { } failure)
        {
            throw failure;
        }

        if (ReadOverride?.Invoke(request) is { } custom)
        {
            return custom;
        }

        var content = Find(request.PluginTypeId, request.Digest).Contents[request.Path];
        var wanted = (int)Math.Min(PluginFilesLimits.ChunkBytes, content.Length - request.Offset);
        return new PluginFileChunk(content.AsSpan((int)request.Offset, wanted).ToArray(), request.Offset + wanted >= content.Length);
    }

    private Offered Find(string pluginTypeId, string digest)
    {
        lock (gate)
        {
            return offered[KeyOf(pluginTypeId, digest)];
        }
    }

    private static string KeyOf(string pluginTypeId, string digest) => $"{digest}/{pluginTypeId}";

    private sealed record Offered(IReadOnlyList<PluginFileEntry> Entries, Dictionary<string, byte[]> Contents);
}
