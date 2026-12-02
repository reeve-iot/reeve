using System.Collections.Concurrent;
using System.Security.Cryptography;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace PluginForPool;

public sealed class StorageFacadeActions : IFixtureFacadeActions
{
    private const int StoredPatternLength = 1024 * 1024;

    private static readonly ConcurrentBag<Stream> OpenStreams = [];

    public IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; } = new Dictionary<string, FixtureFacadeAction>
    {
        ["storage.store"] = async context =>
        {
            if (Storage(context) is not { } storage)
            {
                return "no-storage";
            }

            var key = context.Config["storage"];
            var pattern = new byte[StoredPatternLength];
            for (var index = 0; index < pattern.Length; index++)
            {
                pattern[index] = (byte)((index * 31) + 7);
            }

            await storage.PutStreamAsync(key, new MemoryStream(pattern), pattern.Length, null, context.Token);
            await using var stored = await storage.OpenReadAsync(key, context.Token)
                ?? throw new InvalidOperationException("The stored object cannot be read back.");
            return Convert.ToHexString(await SHA256.HashDataAsync(stored, context.Token));
        },
        ["storage.open"] = async context =>
        {
            if (Storage(context) is not { } storage)
            {
                return "no-storage";
            }

            var stream = await storage.OpenReadAsync(context.Config["storage"], context.Token)
                ?? throw new InvalidOperationException("The object to open does not exist.");
            OpenStreams.Add(stream);
            var first = new byte[1];
            if (await stream.ReadAsync(first, context.Token) != 1)
            {
                throw new InvalidOperationException("The opened object is empty.");
            }

            return "opened";
        },
    };

    private static IObjectStorage? Storage(FacadeContext context) => context.Host.TryGet<IObjectStorageAccess>()?.Storage;
}
