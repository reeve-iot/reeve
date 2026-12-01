using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost;

if (!PoolHostArguments.TryParse(args, out var arguments, out var error))
{
    await Console.Error.WriteLineAsync(error);
    return PoolHostExitCodes.BadArguments;
}

using var shutdown = new CancellationTokenSource();
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    shutdown.Cancel();
});
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

using var loggerFactory = LoggerFactory.Create(logging => logging
    .AddSimpleConsole(options => options.SingleLine = true)
    .AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace));

await using var input = new AnonymousPipeClientStream(PipeDirection.In, arguments.InHandle);
await using var output = new AnonymousPipeClientStream(PipeDirection.Out, arguments.OutHandle);
return await new PoolHostRunner(TimeProvider.System, loggerFactory).RunAsync(input, output, arguments, shutdown.Token);
