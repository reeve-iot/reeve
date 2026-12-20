using System.Security.Cryptography;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;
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

    public static string DigestOf(IEnumerable<(string Path, byte[] Content)> files) =>
        PluginBuildDigest.DigestOf(files.Select(file => (EntryOf(file.Path, file.Content).Sha256, file.Path)).OrderBy(file => file.Path, StringComparer.Ordinal));

    public static string FixtureDigest => fixtureDigest.Value;

    public string Offer(string pluginTypeId, params (string Path, byte[] Content)[] files)
    {
        var ordered = files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        return Offer(pluginTypeId, ordered.Select(file => EntryOf(file.Path, file.Content)).ToList(), ordered);
    }

    public string Offer(string pluginTypeId, IReadOnlyList<PluginFileEntry> entries, params (string Path, byte[] Content)[] contents)
    {
        var digest = ListedDigest(entries);
        lock (gate)
        {
            offered[KeyOf(pluginTypeId, digest)] = new Offered(entries, contents.ToDictionary(file => file.Path, file => file.Content, StringComparer.Ordinal));
        }

        return digest;
    }

    public void ServeInstead(string pluginTypeId, string digest, string otherTypeId, string otherDigest)
    {
        lock (gate)
        {
            offered[KeyOf(pluginTypeId, digest)] = offered[KeyOf(otherTypeId, otherDigest)];
        }
    }

    public string OfferFixtureBuild(string pluginTypeId) =>
        OfferDirectory(pluginTypeId, Path.GetDirectoryName(PoolFixtureAssemblies.PathOf("PluginForPool"))!);

    public (string Entry, string Digest) OfferBuildOf(string pluginTypeId, string assemblyPath) =>
        (Path.GetFileName(assemblyPath), OfferDirectory(pluginTypeId, Path.GetDirectoryName(assemblyPath)!));

    private string OfferDirectory(string pluginTypeId, string root) =>
        Offer(pluginTypeId, PluginBuildDigest.Files(root).Select(file => (file.RelativePath, File.ReadAllBytes(file.FullPath))).ToArray());

    private static string ListedDigest(IReadOnlyList<PluginFileEntry> entries)
    {
        try
        {
            return PluginBuildDigest.DigestOf(entries.Select(entry => (entry.Sha256, entry.Path)));
        }
        catch (ArgumentException)
        {
            return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', entries.Select(entry => entry.Path + ":" + entry.Sha256)))));
        }
    }

    private static readonly Lazy<string> fixtureDigest = new(() =>
    {
        var root = Path.GetDirectoryName(PoolFixtureAssemblies.PathOf("PluginForPool"))!;
        return PluginBuildDigest.DigestOf(PluginBuildDigest.Files(root).Select(file => (EntryOf(file.RelativePath, File.ReadAllBytes(file.FullPath)).Sha256, file.RelativePath)));
    });

    public ScopeGrant Prepared(ScopeGrant grant)
    {
        if (grant.FilesDigest is not null || !Path.IsPathRooted(grant.AssemblyPath) || !File.Exists(grant.AssemblyPath))
        {
            return grant;
        }

        var (entry, digest) = OfferBuildOf(grant.PluginTypeId, grant.AssemblyPath);
        return grant with { AssemblyPath = entry, FilesDigest = digest };
    }

    public void Register(IPoolHandlers handlers)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(PluginFilesTargets.List, json.PluginFilesListRequest, json.PluginFilesListResponse, (request, _, _) => ListAsync(request));
        handlers.Handle(PluginFilesTargets.Read, json.PluginFileReadRequest, json.PluginFileChunk, ReadAsync);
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
