using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Native;

internal sealed partial class NativeHost
{
    private static readonly HandleTable<NativeHost> Open = new();

    private readonly NativeType type;
    private readonly ExecutionContext? context = ExecutionContext.Capture();
    private readonly CancellationTokenSource givenUp = new();
    private readonly CancellationTokenSource ended = new();
    private readonly CancellationTokenRegistration givingUp;
    private readonly bool ownsState;
    private readonly bool forCall;
    private bool outlivesReply;
    private ConcurrentDictionary<(string Code, string Message), Exception>? failedCalls;
    private NativeOperation? answered;

    private NativeHost(NativeType type, NativeScopes scope, IPluginHostServices services, NativePlugin? plugin, WorkflowBlockContext? run, HostState? state, CancellationToken? call)
    {
        this.type = type;
        Scope = scope;
        Services = services;
        Plugin = plugin;
        Run = run;
        ownsState = state is null;
        State = state ?? new HostState();
        forCall = call is not null;
        failedCalls = forCall ? new() : null;
        Handle = Open.Add(this);
        if (forCall)
        {
            plugin?.Opened(this);
        }

        givingUp = (call ?? CancellationToken.None).UnsafeRegister(static host => ((NativeHost)host!).GiveUp(), this);
    }

    public nint Handle { get; }

    public NativeScopes Scope { get; }

    public IPluginHostServices Services { get; }

    public NativePlugin? Plugin { get; }

    public Guid? InstanceId => Plugin?.InstanceId;

    public WorkflowBlockContext? Run { get; }

    public HostState State { get; }

    public IPoolCaller Pool => type.Pool;

    public bool IsOfRepairFlow => answered == NativeOperations.RepairFlowStart || answered == NativeOperations.RepairFlowSubmit;
    public NativeHost Holder => IsOfRepairFlow && Plugin is { } plugin ? plugin.Host : this;


    public bool IsGivenUp => givenUp.IsCancellationRequested;

    public ILogger Logger => Run?.Logger ?? Services.Logger;

    public static NativeHost ForInstance(NativeType type, IPluginHostServices services, NativePlugin plugin) =>
        new(type, NativeScopes.Instance, services, plugin, null, null, null);

    public static NativeHost ForCall(NativeType type, NativePlugin plugin, IPluginHostServices? services, CancellationToken cancellationToken) =>
        new(type, NativeScopes.Instance, services ?? plugin.Host.Services, plugin, null, services is null ? plugin.Host.State : null, cancellationToken);

    public static NativeHost ForType(NativeType type, IPluginHostServices services, CancellationToken cancellationToken) =>
        new(type, NativeScopes.Type, services, null, null, null, cancellationToken);

    public static NativeHost ForSubscription(NativeType type, IPluginHostServices services) =>
        new(type, NativeScopes.Type, services, null, null, null, null) { outlivesReply = true, failedCalls = new() };

    public static NativeHost ForRun(NativeType type, WorkflowBlockContext run, CancellationToken cancellationToken) =>
        new(type, NativeScopes.Run, ((PoolBlockHostServices)run.HostServices!).Inner, null, run, null, cancellationToken);

    public static NativeHost Of(nint handle) =>
        handle == 0 ? throw LibraryException.Argument("host is NULL.") : Open.Find(handle) ?? throw LibraryException.HostEnded();

    public T? Find<T>()
        where T : class =>
        Run is { } run ? run.HostServices!.TryGet<T>() : Services.TryGet<T>();

    public T Service<T>(string name)
        where T : class =>
        Find<T>() ?? throw NativeFailure.ServiceUnavailable(name);

    public async Task<string> CallAsync(string operation, string? request)
    {
        try
        {
            return await RunAsync(operation, request).ConfigureAwait(false);
        }
        catch (Exception exception) when (failedCalls is { } failures && exception is not (LibraryException or NativeFailure))
        {
            var error = NativeFailures.Of(exception);
            failures[(error.Code, error.Message)] = exception;
            throw;
        }
    }

    public bool WaitUntilGivenUp(int milliseconds)
    {
        WaitHandle.WaitAny([givenUp.Token.WaitHandle, ended.Token.WaitHandle], milliseconds);
        return ended.IsCancellationRequested ? throw LibraryException.HostEnded() : givenUp.IsCancellationRequested;
    }

    public void GiveUp() => givenUp.Cancel();

    public void End()
    {
        if (Open.Take(Handle) is null)
        {
            return;
        }

        Plugin?.Ended(this);
        givingUp.Unregister();
        ended.Cancel();
        if (ownsState)
        {
            _ = PluginCalls.Observed(State.DisposeAsync().AsTask(), exception => LogStateFailed(Logger, exception));
        }
    }

    public async Task<TResponse> AskAsync<TRequest, TResponse>(
        NativeOperation<TRequest, TResponse> operation,
        TRequest request,
        Func<NativeError, Exception>? failed,
        Action<TResponse>? late,
        CancellationToken cancellationToken)
        where TRequest : class
        where TResponse : class
    {
        if (!type.Answers(operation))
        {
            End();
            throw new NotSupportedException($"The plugin does not answer {operation.Name}.");
        }

        answered = operation;
        var json = NativeJson.Write(request);
        var reply = new NativeReply(outlivesReply ? null : End);
        try
        {
            Start(() => type.Table.Call(Plugin?.Instance ?? 0, this, operation.Name, json, reply));
        }
        catch
        {
            NativeReply.TrySettle(reply.Handle, new NativeAnswer(null, null));
            throw;
        }

        try
        {
            return Read(operation, await reply.Answer.WaitAsync(cancellationToken).ConfigureAwait(false), failed);
        }
        catch (OperationCanceledException) when (late is not null)
        {
            _ = PluginCalls.Observed(TakeLateAsync(operation, reply.Answer, late), exception => LogLateFailed(Logger, exception, operation.Name));
            throw;
        }
    }

    private Task<string> RunAsync(string operation, string? request)
    {
        var cancellationToken = forCall ? givenUp.Token : CancellationToken.None;
        if (context is null)
        {
            return type.Operations.RunAsync(this, operation, request, cancellationToken);
        }

        Task<string>? call = null;
        ExecutionContext.Run(context, _ => call = type.Operations.RunAsync(this, operation, request, cancellationToken), null);
        return call!;
    }

    private async Task TakeLateAsync<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, Task<NativeAnswer> answer, Action<TResponse> late)
        where TRequest : class
        where TResponse : class
    {
        if (await answer.ConfigureAwait(false) is { Error: null } given)
        {
            late(Read(operation, given, null));
        }
    }

    private TResponse Read<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, NativeAnswer answer, Func<NativeError, Exception>? failed)
        where TRequest : class
        where TResponse : class
    {
        if (answer.Error is { } error)
        {
            throw failedCalls?.GetValueOrDefault((error.Code, error.Message)) ?? failed?.Invoke(error) ?? NativeFailures.ToException(error);
        }

        failedCalls = null;
        try
        {
            return NativeJson.Read<TResponse>(answer.Json);
        }
        catch (JsonException exception)
        {
            throw new NativeFailure(NativeErrorCodes.InvalidJson, $"The plugin's answer to {operation.Name} cannot be read: {exception.Message}");
        }
    }

    private void Start(Action callback)
    {
        if (Plugin is { } plugin)
        {
            plugin.RunCallback(callback);
        }
        else
        {
            _ = PluginThread.Run(callback);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing what a call of the plugin left open failed.")]
    private static partial void LogStateFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The late answer of the plugin to {Operation} could not be cleaned up.")]
    private static partial void LogLateFailed(ILogger logger, Exception exception, string operation);
}
