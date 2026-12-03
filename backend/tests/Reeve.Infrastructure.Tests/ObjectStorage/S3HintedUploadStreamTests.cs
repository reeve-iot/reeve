using System.IO.Pipelines;
using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class S3HintedUploadStreamTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private const long Cap = 1024;

    [Fact]
    public async Task The_last_hinted_byte_is_not_released_before_the_source_ends()
    {
        var source = new Pipe();
        await source.Writer.WriteAsync(new byte[] { 1, 2, 3, 4, 5 });
        await using var upload = new S3ObjectStorageBackend.HintedUploadStream(source.Reader.AsStream(), Cap, 5);
        var buffer = new byte[16];

        var first = await upload.ReadAsync(buffer).AsTask().WaitAsync(Guard);
        var last = upload.ReadAsync(buffer).AsTask();

        first.Should().Be(4);
        upload.Position.Should().Be(4);
        last.IsCompleted.Should().BeFalse();
        await source.Writer.CompleteAsync();
        (await last.WaitAsync(Guard)).Should().Be(1);
        buffer[0].Should().Be(5);
        (await upload.ReadAsync(buffer).AsTask().WaitAsync(Guard)).Should().Be(0);
    }

    [Fact]
    public async Task A_source_that_fails_after_its_last_byte_fails_the_read_instead_of_releasing_it()
    {
        var source = new Pipe();
        await source.Writer.WriteAsync(new byte[] { 1, 2, 3, 4, 5 });
        await using var upload = new S3ObjectStorageBackend.HintedUploadStream(source.Reader.AsStream(), Cap, 5);
        var buffer = new byte[16];
        await upload.ReadAsync(buffer).AsTask().WaitAsync(Guard);

        var next = upload.ReadAsync(buffer).AsTask();
        await source.Writer.CompleteAsync(new IOException("the upload was aborted"));

        await next.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task A_source_longer_than_its_hint_is_refused()
    {
        var source = new Pipe();
        await source.Writer.WriteAsync(new byte[] { 1, 2, 3, 4, 5, 6 });
        await using var upload = new S3ObjectStorageBackend.HintedUploadStream(source.Reader.AsStream(), Cap, 5);

        var read = async () =>
        {
            var buffer = new byte[16];
            while (await upload.ReadAsync(buffer).AsTask().WaitAsync(Guard) > 0)
            {
            }
        };

        await read.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_source_shorter_than_its_hint_is_refused()
    {
        var source = new Pipe();
        await source.Writer.WriteAsync(new byte[] { 1, 2, 3 });
        await source.Writer.CompleteAsync();
        await using var upload = new S3ObjectStorageBackend.HintedUploadStream(source.Reader.AsStream(), Cap, 5);

        var read = async () =>
        {
            var buffer = new byte[16];
            while (await upload.ReadAsync(buffer).AsTask().WaitAsync(Guard) > 0)
            {
            }
        };

        var refusal = (await read.Should().ThrowAsync<ArgumentException>()).Which;
        refusal.Message.Should().Contain("5").And.Contain("3");
    }

    [Fact]
    public async Task A_source_that_ends_at_its_hint_is_read_whole()
    {
        var content = Enumerable.Range(0, 300).Select(index => (byte)index).ToArray();
        var source = new Pipe();
        await source.Writer.WriteAsync(content);
        await source.Writer.CompleteAsync();
        await using var upload = new S3ObjectStorageBackend.HintedUploadStream(source.Reader.AsStream(), Cap, content.Length);
        using var copy = new MemoryStream();

        await upload.CopyToAsync(copy).WaitAsync(Guard);

        copy.ToArray().Should().Equal(content);
        upload.TotalRead.Should().Be(content.Length);
        upload.Position.Should().Be(content.Length);
    }
}
