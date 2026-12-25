using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Protocol.Python;
using Reeve.PluginHost.Python;

namespace Reeve.PluginHost.Tests.Python;

internal sealed class PythonTestArchive : HttpMessageHandler
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly byte[] content = Pack();
    private readonly Lock gate = new();
    private readonly List<Uri> requests = [];

    public IReadOnlyList<string> Published { get; set; } = ["3.14.11"];

    public bool Offline { get; set; }

    public bool Changed { get; set; }

    public Held? HeldList { get; set; }

    public Held? HeldArchive { get; set; }

    public IReadOnlyList<Uri> Requests
    {
        get
        {
            lock (gate)
            {
                return [.. requests];
            }
        }
    }

    public IEnumerable<string> Downloads =>
        Requests.Where(static address => !IsList(address)).Select(address => Published.Single(version => address.AbsoluteUri.Contains($"/cpython-{version}%2B", StringComparison.Ordinal)));

    public PythonRuntime RuntimeIn(string folder, string choice = "3.14", PythonSource? source = null, TimeProvider? clock = null, ILogger? logger = null, PythonLimits? limits = null, CancellationToken stop = default)
    {
        logger ??= NullLogger.Instance;
        return new PythonRuntime(PythonChoice.Find(choice)!, source ?? new PythonSource(null), new PythonFolder(folder, logger), limits ?? PythonLimits.Default, clock ?? TimeProvider.System, logger, () => this, stop);
    }

    public async Task<byte[]> ReadAsync(Uri address, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            requests.Add(address);
        }

        if ((IsList(address) ? HeldList : HeldArchive) is { } held)
        {
            held.Reached.TrySetResult();
            await held.Released.Task.WaitAsync(cancellationToken);
        }

        return IsList(address) ? [.. string.Concat(Published.SelectMany(Lines)).Select(static letter => (byte)letter)]
            : Changed ? [.. content, 0]
            : content;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Offline
            ? throw new HttpRequestException("no route to the host")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(await ReadAsync(request.RequestUri!, cancellationToken)) };

    protected override void Dispose(bool disposing)
    {
    }

    private static bool IsList(Uri address) => address.AbsolutePath.EndsWith("/SHA256SUMS", StringComparison.Ordinal);

    private IEnumerable<string> Lines(string version)
    {
        var right = Convert.ToHexStringLower(SHA256.HashData(content));
        var other = new string('0', 64);
        var machine = PythonArchive.Machine;
        var otherMachine = machine == "aarch64" ? "x86_64" : "aarch64";
        yield return Line(other, $"{otherMachine}-unknown-linux-gnu-install_only_stripped");
        yield return Line(other, $"{machine}-unknown-linux-musl-install_only_stripped");
        yield return Line(other, $"{machine}-unknown-linux-gnu-freethreaded-install_only_stripped");
        yield return Line(other, $"{machine}-unknown-linux-gnu-install_only");
        yield return Line(right, $"{machine}-unknown-linux-gnu-install_only_stripped");

        string Line(string hash, string kind) => $"{hash}  cpython-{version}+20261215-{kind}.tar.gz\n";
    }

    private static byte[] Pack()
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "python/bin/python3.14") { DataStream = new MemoryStream("interpreter"u8.ToArray()) });
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "python/bin/python3") { LinkName = "python3.14" });
        }

        return packed.ToArray();
    }

    internal sealed class Held
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync() => Reached.Task.WaitAsync(HangGuard);
    }
}
