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
        ["storage.hold-upload"] = context =>
        {
            if (Storage(context) is not { } storage)
            {
                return Task.FromResult<object?>("no-storage");
            }

            var source = new HeldSource(context.Config["upload-gate"], () => context.Probe("upload-held"));
            _ = Task.Run(async () =>
            {
                try
                {
                    await storage.PutStreamAsync(context.Config["upload-key"], source, null, null, CancellationToken.None);
                    context.Probe("upload-ended:committed");
                }
                catch (Exception exception)
                {
                    context.Probe($"upload-ended:{exception.GetType().Name}");
                }
            });
            return Task.FromResult<object?>("holding");
        },
    };

    private static IObjectStorage? Storage(FacadeContext context) => context.Host.TryGet<IObjectStorageAccess>()?.Storage;

    private sealed class HeldSource(string gate, Action held) : Stream
    {
        private int reads;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                buffer.Span[0] = 1;
                return 1;
            }

            held();
            await Task.Run(() => FixtureGates.WaitForFile(gate, FixtureGates.Bound, CancellationToken.None), CancellationToken.None);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
