using System.Security.Cryptography;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using LaunchedPlugin = Reeve.PluginHost.NativePlugins.NativePlugin;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class LaunchedSide : Side
{
    private const long MemoryLimit = 512 << 20;

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("launched-");
    private readonly NativeStarter starter = new();
    private readonly LaunchedPlugin plugin;
    private FrameLink? link;

    private LaunchedSide(NativeBuild build)
    {
        File.Copy(build.PluginPath, EntryPath);
        new NativePluginFile(PluginTypeId, "7.8.9", NativeBuild.PluginName, PluginDeclarations.Of(TwinSide.Description)).WriteTo(directory.FullName);
        var settings = new NativePluginSettings(build.LibraryDirectory, MemoryLimit);
        var landlock = new LandlockCheck(settings, starter, Host.CreateLogger("Landlock"));
        plugin = new LaunchedPlugin(
            new NativeSurroundings(settings, starter, landlock, Host.Linked, TimeProvider.System),
            new FetchedBuild(PluginTypeId, directory.FullName, [.. directory.EnumerateFiles().Select(EntryOf)], Host.CreateLogger("Files")));
    }

    public Task<NativeExit> Ended => plugin.Ended;

    public CancellationToken Crash => plugin.Crash;

    protected override string EntryPath => Path.Combine(directory.FullName, NativeBuild.PluginName);

    public static async Task<LaunchedSide> StartAsync(NativeBuild build)
    {
        var side = new LaunchedSide(build);
        try
        {
            side.link = (await side.plugin.Ready).Link;
            return side;
        }
        catch
        {
            await side.DisposeAsync();
            throw;
        }
    }

    public async Task<NativeExit> EndAsync()
    {
        await plugin.StopAsync();
        return await plugin.Ended;
    }

    public override Task<EnvelopeOutcome> SendAsync(string target, ReadOnlyMemory<byte> payload, IReadOnlyDictionary<string, string>? meta, CancellationToken cancellationToken) =>
        link!.SendAsync(target, payload, default, meta, cancellationToken);

    public override void Feed(FeedFrame frame) => link!.PostFeed(InstanceId, frame);

    public override async ValueTask DisposeAsync()
    {
        await plugin.ShutDownAsync();
        starter.Dispose();
        directory.Delete(recursive: true);
    }

    private static PluginFileEntry EntryOf(FileInfo file) =>
        new(file.Name, file.Length, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file.FullName))));
}
