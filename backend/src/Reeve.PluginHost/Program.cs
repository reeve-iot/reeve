using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost;

Environment.Exit(await RunHostAsync(args));
return 0;

static async Task<int> RunHostAsync(string[] args)
{
    using var exitBound = new PoolExitBound(TimeProvider.System, Environment.Exit, Console.Error);
    PoolHostArguments? arguments = null;
    PoolConnectSettings? settings = null;
    string? error;
    var connects = args.Length == 0 && Environment.GetEnvironmentVariable(PoolConnectSettings.PoolIdVariable) is not null;
    if (connects
        ? !PoolConnectSettings.TryRead(Environment.GetEnvironmentVariable, ReadTokenFile, out settings, out error)
        : !PoolHostArguments.TryParse(args, out arguments, out error))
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

    try
    {
        if (settings is not null)
        {
            var connectedRunner = new PoolHostRunner(TimeProvider.System, loggerFactory, exitBound);
            return await new ConnectedPoolHost(settings, TimeProvider.System, loggerFactory, connectedRunner, new ReconnectBackoff()).RunAsync(shutdown.Token);
        }

        await using var input = await OpenAsync(PipeDirection.In, arguments.InHandle, "--in");
        if (input is null)
        {
            return PoolHostExitCodes.BadArguments;
        }

        await using var output = await OpenAsync(PipeDirection.Out, arguments.OutHandle, "--out");
        if (output is null)
        {
            return PoolHostExitCodes.BadArguments;
        }

        return await new PoolHostRunner(TimeProvider.System, loggerFactory, exitBound).RunAsync(input, output, arguments!, shutdown.Token);
    }
    catch (Exception exception)
    {
        loggerFactory.CreateLogger("Reeve.PluginHost").LogCritical(exception, "The pool process failed.");
        return PoolHostExitCodes.Failed;
    }
}

static string? ReadTokenFile(string path)
{
    try
    {
        return File.ReadAllText(path);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
        return null;
    }
}

static async Task<AnonymousPipeClientStream?> OpenAsync(PipeDirection direction, string handle, string option)
{
    try
    {
        return new AnonymousPipeClientStream(direction, handle);
    }
    catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
    {
        await Console.Error.WriteLineAsync($"The handle given to {option} cannot be opened as a pipe.");
        return null;
    }
}
