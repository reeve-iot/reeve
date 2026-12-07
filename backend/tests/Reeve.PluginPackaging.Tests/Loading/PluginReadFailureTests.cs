using AwesomeAssertions;
using Reeve.PluginPackaging.Loading;
using Xunit;

namespace Reeve.PluginPackaging.Tests.Loading;

public sealed class PluginReadFailureTests
{
    [Theory]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(FileNotFoundException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(FileLoadException), false)]
    [InlineData(typeof(BadImageFormatException), false)]
    public void A_file_that_could_not_be_opened_is_a_read_failure_and_a_bad_file_is_not(Type exceptionType, bool isRead)
    {
        PluginReadFailure.Is((Exception)Activator.CreateInstance(exceptionType)!).Should().Be(isRead);
    }
}
