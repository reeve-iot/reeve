using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class S3DownloadIdleTimeoutTests
{
    [Fact]
    public async Task A_download_body_that_stops_sending_fails_with_a_timeout()
    {
        await using var body = new S3ObjectStorageBackend.IdleTimeoutReadStream(new StalledStream(), TimeSpan.FromMilliseconds(50));

        var read = async () => await body.ReadAsync(new byte[16]);

        await read.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task A_caller_that_gives_up_on_a_download_gets_its_cancellation_not_a_timeout()
    {
        await using var body = new S3ObjectStorageBackend.IdleTimeoutReadStream(new StalledStream(), TimeSpan.FromMinutes(5));
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var read = async () => await body.ReadAsync(new byte[16], caller.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
