using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Reeve.PluginHost.Python;

namespace Reeve.PluginHost.Tests.Python;

internal sealed class PythonTestArchive : HttpMessageHandler
{
    private readonly byte[] content = Pack();

    public IReadOnlyList<string> Published { get; set; } = ["3.14.11"];

    public List<string> Downloads { get; } = [];

    public bool Offline { get; set; }

    public bool Changed { get; set; }

    public PythonRuntime RuntimeIn(string folder, string choice = "3.14") =>
        new(PythonChoice.All.Single(known => known.Name == choice), folder, () => this);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Offline)
        {
            throw new HttpRequestException("no route to the host");
        }

        if (request.RequestUri == PythonArchive.List)
        {
            return Answer(new StringContent(string.Concat(Published.SelectMany(Lines))));
        }

        Downloads.Add(Published.Single(version => request.RequestUri!.AbsoluteUri.Contains($"/20261215/cpython-{version}%2B20261215-{PythonArchive.Machine}-", StringComparison.Ordinal)));
        return Answer(new ByteArrayContent(Changed ? [.. content, 0] : content));
    }

    protected override void Dispose(bool disposing)
    {
    }

    private static Task<HttpResponseMessage> Answer(HttpContent body) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });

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
}
