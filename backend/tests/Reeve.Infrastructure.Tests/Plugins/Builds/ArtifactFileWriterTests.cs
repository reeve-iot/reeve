using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Builds;

public sealed class ArtifactFileWriterTests
{
    [Fact]
    public async Task A_write_or_a_flush_the_file_cannot_take_is_named_as_the_temporary_directory()
    {
        await using var writer = new ArtifactFileWriter(new FullDisk());
        Func<Task>[] operations =
        [
            () => writer.WriteAsync(new byte[1]).AsTask(),
            () => writer.WriteAsync(new byte[1], 0, 1),
            () => Task.Run(() => writer.Write(new byte[1], 0, 1)),
            () => writer.FlushAsync(),
            () => Task.Run(writer.Flush),
        ];

        foreach (var operation in operations)
        {
            var refusal = (await operation.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
            refusal.Message.Should().Contain("temporary directory").And.NotContain(FullDisk.FilePath);
            refusal.InnerException.Should().BeOfType<IOException>().Which.Message.Should().Contain(FullDisk.FilePath);
        }
    }

    private sealed class FullDisk : MemoryStream
    {
        public const string FilePath = "scratch/build.artifact";

        private static IOException Full() => new($"No space left on device : '{FilePath}'");

        public override void Write(ReadOnlySpan<byte> buffer) => throw Full();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(Full());

        public override void Flush() => throw Full();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.FromException(Full());
    }
}
