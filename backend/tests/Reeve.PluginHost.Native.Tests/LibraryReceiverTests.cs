using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class LibraryReceiverTests
{
    [Fact]
    public async Task A_call_that_comes_before_the_library_is_ready_waits_for_it()
    {
        var receiver = new LibraryReceiver();
        var early = receiver.CallAsync(new LinkCall(new PoolRequestContext("echo", new Dictionary<string, string>()), Encoding.UTF8.GetBytes("{}"), default), CancellationToken.None);
        var handlers = new PoolHandlerRegistry();
        handlers.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        handlers.Seal();

        early.IsCompleted.Should().BeFalse();
        receiver.Open(new EnvelopeDispatcher(handlers, TimeProvider.System, NullLogger.Instance), null!);

        (await early).Should().BeOfType<EnvelopeOutcome.Ok>();
    }
}
