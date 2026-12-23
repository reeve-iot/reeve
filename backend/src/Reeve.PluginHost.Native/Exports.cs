using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Link;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal static unsafe partial class Exports
{
    private const int LogBytes = 4 * LogWindow.TextLength;

    private static readonly byte* SdkVersion = Utf8.Copy(
        typeof(NativeOperations).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]);

    [UnmanagedCallersOnly(EntryPoint = "reeve_run", CallConvs = [typeof(CallConvCdecl)])]
    public static int Run(ReevePlugin* plugin, int argc, byte** argv)
    {
        try
        {
            LibraryRun.Start(PluginTable.Read(plugin));
            return NativeStatus.Ok;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return LastError.Set(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_call", CallConvs = [typeof(CallConvCdecl)])]
    public static int Call(nint host, byte* operation, byte* request, byte** response)
    {
        if (response != null)
        {
            *response = null;
        }

        try
        {
            var answer = NativeHost.Of(host).CallAsync(Utf8.Read(operation, "operation"), Utf8.ReadOptional(request, "request_json")).GetAwaiter().GetResult();
            if (response != null)
            {
                *response = Utf8.Copy(answer);
            }

            return NativeStatus.Ok;
        }
        catch (Exception exception)
        {
            return LastError.Set(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_call_async", CallConvs = [typeof(CallConvCdecl)])]
    public static int CallAsync(nint host, byte* operation, byte* request, delegate* unmanaged[Cdecl]<void*, int, byte*, byte*, void> done, void* state)
    {
        try
        {
            if (done == null)
            {
                throw LibraryException.Argument("done is NULL.");
            }

            var call = NativeHost.Of(host).CallAsync(Utf8.Read(operation, "operation"), Utf8.ReadOptional(request, "request_json"));
            var (callback, user) = ((nint)done, (nint)state);
            call.ContinueWith(
                finished => PluginThread.RunSurely(() => Finish(finished, callback, user)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return NativeStatus.Ok;
        }
        catch (Exception exception)
        {
            return LastError.Set(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_reply_ok", CallConvs = [typeof(CallConvCdecl)])]
    public static void ReplyOk(nint reply, byte* response)
    {
        try
        {
            Settle(reply, new NativeAnswer(Utf8.ReadOptional(response, "response_json"), null));
        }
        catch (LibraryException exception)
        {
            Settle(reply, new NativeAnswer(null, NativeFailures.Of(exception)));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_reply_fail", CallConvs = [typeof(CallConvCdecl)])]
    public static void ReplyFail(nint reply, byte* code, byte* message, byte* details)
    {
        try
        {
            var error = new NativeError(
                Utf8.ReadOptional(code, "code") ?? NativeErrorCodes.Failed,
                Utf8.ReadOptional(message, "message") ?? "The plugin gave no reason.",
                Utf8.ReadOptional(details, "details_json") is { } json ? LibraryException.Reading("details_json", () => JsonElement.Parse(json)) : null);
            Settle(reply, new NativeAnswer(null, error));
        }
        catch (LibraryException exception)
        {
            Settle(reply, new NativeAnswer(null, NativeFailures.Of(exception)));
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_cancelled", CallConvs = [typeof(CallConvCdecl)])]
    public static int Cancelled(nint host, int milliseconds)
    {
        try
        {
            if (milliseconds < 0)
            {
                throw LibraryException.Argument("wait_ms is negative.");
            }

            return NativeHost.Of(host).WaitUntilGivenUp(milliseconds) ? 1 : 0;
        }
        catch (Exception exception)
        {
            return LastError.Set(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_log", CallConvs = [typeof(CallConvCdecl)])]
    public static void Log(nint host, int level, byte* message)
    {
        try
        {
            if (level is < (int)LogLevel.Trace or > (int)LogLevel.Critical)
            {
                throw LibraryException.Argument($"{level} is not a level of the log.");
            }

            LogPluginMessage(NativeHost.Of(host).Logger, (LogLevel)level, Utf8.Read(message, "message", LogBytes));
        }
        catch (LibraryException exception)
        {
            LastError.Set(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_free", CallConvs = [typeof(CallConvCdecl)])]
    public static void Free(byte* text) => Utf8.Free(text);

    [UnmanagedCallersOnly(EntryPoint = "reeve_last_error", CallConvs = [typeof(CallConvCdecl)])]
    public static int GetLastError(byte** error)
    {
        if (error == null)
        {
            return LastError.Set(LibraryException.Argument("error_json is NULL."));
        }

        *error = LastError.Current is { } current ? Utf8.Copy(NativeJson.Write(current)) : null;
        return NativeStatus.Ok;
    }

    [UnmanagedCallersOnly(EntryPoint = "reeve_sdk_version", CallConvs = [typeof(CallConvCdecl)])]
    public static byte* GetSdkVersion() => SdkVersion;

    private static void Settle(nint reply, NativeAnswer answer)
    {
        if (!NativeReply.TrySettle(reply, answer))
        {
            LibraryRun.ReplyRepeated();
        }
    }

    private static void Finish(Task<string> call, nint done, nint state)
    {
        var callback = (delegate* unmanaged[Cdecl]<void*, int, byte*, byte*, void>)done;
        try
        {
            using var response = new Utf8(call.GetAwaiter().GetResult());
            callback((void*)state, NativeStatus.Ok, response.Pointer, null);
        }
        catch (Exception exception)
        {
            using var error = new Utf8(NativeJson.Write(NativeFailures.Of(exception)));
            callback((void*)state, NativeFailures.StatusOf(exception), null, error.Pointer);
        }
    }

    [LoggerMessage(Message = "{PluginMessage}")]
    private static partial void LogPluginMessage(ILogger logger, LogLevel level, string pluginMessage);
}
