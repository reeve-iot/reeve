using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;

namespace Reeve.PluginHost;

internal static class PoolHostProgram
{
    public static async Task<int> Main(string[] args)
    {
        var exitCode = await RunHostAsync(args);
        Environment.Exit(exitCode);
        return exitCode;
    }

    private static async Task<int> RunHostAsync(string[] args)
    {
        using var exitBound = new PoolExitBound(TimeProvider.System, Environment.Exit, Console.Error);
        if (args.Length == 0 && Environment.GetEnvironmentVariable(PoolConnectSettings.PoolIdVariable) is not null)
        {
            return await RunConnectedAsync(exitBound);
        }

        await Console.Error.WriteLineAsync(PoolConnectSettings.RefusedStartText);
        return PoolHostExitCodes.BadArguments;
    }

    private static async Task<int> RunConnectedAsync(PoolExitBound exitBound)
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

        return await RunUntilStoppedAsync(utcTimestamp: true, async (loggerFactory, stop) =>
        {
            if (!PoolProcess.TryCreate(settings, PoolAdvertisement.ReadHostAddresses(), TimeProvider.System, loggerFactory, exitBound, null, null, out var process, out var error))
            {
                await Console.Error.WriteLineAsync(error);
                return PoolHostExitCodes.BadArguments;
            }

            return await process.RunAsync(stop);
        });
    }

    private static async Task<int> RunUntilStoppedAsync(bool utcTimestamp, Func<ILoggerFactory, CancellationToken, Task<int>> run)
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

    private static string? ReadTokenFile(string path)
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
}
