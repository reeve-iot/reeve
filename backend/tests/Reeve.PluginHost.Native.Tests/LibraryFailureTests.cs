using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class LibraryFailureTests
{
    [Fact]
    public void A_program_that_was_not_started_by_the_pool_fails_in_the_library()
    {
        var failure = Assert.Throws<LibraryException>(() => LibraryRun.Start(new ScriptedPlugin([]).Type.Table));

        NativeFailures.StatusOf(failure).Should().Be(NativeStatus.Internal);
        NativeFailures.Of(failure).Code.Should().Be(NativeErrorCodes.Internal);
        failure.Message.Should().Contain("started by Reeve");
    }

    [Fact]
    public void A_defect_of_the_library_is_not_told_as_an_answer_of_the_host()
    {
        NativeFailures.StatusOf(new NullReferenceException()).Should().Be(NativeStatus.Internal);
        NativeFailures.Of(new NullReferenceException()).Code.Should().Be(NativeErrorCodes.Internal);
        NativeFailures.StatusOf(new PoolCallException(PoolCallCodes.HandlerFailed, "no")).Should().Be(NativeStatus.Failed);
    }
}
