using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost;
using Reeve.PluginHost.Files;

Environment.Exit(await RunHostAsync(args));
return 0;

static async Task<int> RunHostAsync(string[] args)
{
    using var exitBound = new PoolExitBound(TimeProvider.System, Environment.Exit, Console.Error);
    if (args.Length == 0 && Environment.GetEnvironmentVariable(PoolConnectSettings.PoolIdVariable) is not null)
    {
        return await RunConnectedAsync(exitBound);
    }

    if (!PoolHostArguments.TryParse(args, out var arguments, out var error))
    {
        await Console.Error.WriteLineAsync(error);
        return PoolHostExitCodes.BadArguments;
    }

    return await RunUntilStoppedAsync(utcTimestamp: false, async (loggerFactory, stop) =>
    {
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

        return await new PoolHostRunner(TimeProvider.System, loggerFactory, exitBound, connectsFromOutside: false).RunAsync(input, output, arguments, stop);
    });
}

static async Task<int> RunConnectedAsync(PoolExitBound exitBound)
{
    if (!PoolConnectSettings.TryRead(Environment.GetEnvironmentVariable, ReadTokenFile, out var settings, out var settingsError))
    {
        await Console.Error.WriteLineAsync(settingsError);
        return PoolHostExitCodes.BadArguments;
    }

    try
    {
        settings.ReadyMarker?.Lower();
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        await Console.Error.WriteLineAsync($"{PoolConnectSettings.ReadyFileVariable} names a file that cannot be removed: {exception.Message}");
        return PoolHostExitCodes.BadArguments;
    }

    try
    {
        settings.FilesDirectory.Prepare();
    }
    catch (PoolFileDirectoryException exception)
    {
        await Console.Error.WriteLineAsync(exception.Message);
        return PoolHostExitCodes.BadArguments;
    }

    return await RunUntilStoppedAsync(utcTimestamp: true, (loggerFactory, stop) =>
    {
        var runner = new PoolHostRunner(TimeProvider.System, loggerFactory, exitBound, connectsFromOutside: true, filesDirectory: settings.FilesDirectory, readyMarker: settings.ReadyMarker);
        return new ConnectedPoolHost(settings, TimeProvider.System, loggerFactory, runner, new ReconnectBackoff()).RunAsync(stop);
    });
}

static async Task<int> RunUntilStoppedAsync(bool utcTimestamp, Func<ILoggerFactory, CancellationToken, Task<int>> run)
{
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

    using var loggerFactory = PoolConsoleLogging.Create(utcTimestamp);

    try
    {
        return await run(loggerFactory, shutdown.Token);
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
