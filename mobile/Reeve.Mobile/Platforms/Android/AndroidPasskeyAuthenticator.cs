using Android.Content;
using Android.OS;
using Android.Runtime;
using AndroidX.Credentials;
using AndroidX.Credentials.Exceptions;
using AndroidX.Credentials.Exceptions.DomErrors;
using AndroidX.Credentials.Exceptions.PublicKeyCredential;
using Java.Util.Concurrent;
using Reeve.Mobile.Core.Abstractions;
using PlatformPublicKeyCredential = AndroidX.Credentials.PublicKeyCredential;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidPasskeyAuthenticator : IPasskeyAuthenticator
{
    private static readonly IReadOnlyDictionary<string, PasskeyOutcome> ErrorClassOutcomes = BuildErrorClassOutcomes();

    public bool IsSupported
    {
        get
        {
            var context = ResolveContext();
            if (context is null)
            {
                return false;
            }

            try
            {
                _ = CredentialManager.Create(context);
                return true;
            }
            catch (Java.Lang.Throwable)
            {
                return false;
            }
        }
    }

    public Task<PasskeyResult> GetAssertionAsync(string requestJson, CancellationToken cancellationToken = default) =>
        RunAsync(
            requestJson,
            static (manager, context, request, signal, executor, bridge) =>
            {
                var option = new GetPublicKeyCredentialOption(request);
                var getRequest = new GetCredentialRequest.Builder()
                    .AddCredentialOption(option)
                    .Build();
                manager.GetCredentialAsync(context, getRequest, signal, executor, bridge);
            },
            static value => value is GetCredentialResponse response
                && response.Credential is PlatformPublicKeyCredential credential
                    ? credential.AuthenticationResponseJson
                    : null,
            cancellationToken);

    public Task<PasskeyResult> CreateCredentialAsync(string requestJson, CancellationToken cancellationToken = default) =>
        RunAsync(
            requestJson,
            static (manager, context, request, signal, executor, bridge) =>
            {
                var createRequest = new CreatePublicKeyCredentialRequest(request);
                manager.CreateCredentialAsync(context, createRequest, signal, executor, bridge);
            },
            static value => value is CreatePublicKeyCredentialResponse created ? created.RegistrationResponseJson : null,
            cancellationToken);

    private static async Task<PasskeyResult> RunAsync(
        string requestJson,
        Action<ICredentialManager, Context, string, CancellationSignal, IExecutor, CallbackBridge> invoke,
        Func<Java.Lang.Object?, string?> readResponseJson,
        CancellationToken cancellationToken)
    {
        var activity = Platform.CurrentActivity;
        if (activity is null)
        {
            return PasskeyAttempt.Unavailable(PasskeyAttempt.NoForegroundActivity);
        }

        ICredentialManager manager;
        try
        {
            manager = CredentialManager.Create(activity);
        }
        catch (Java.Lang.Throwable)
        {
            return PasskeyAttempt.Unavailable(PasskeyAttempt.NoCredentialManager);
        }

        using var signal = new CancellationSignal();
        using var registration = cancellationToken.Register(signal.Cancel);
        var bridge = new CallbackBridge();

        invoke(manager, activity, requestJson, signal, InlineExecutor.Instance, bridge);

        var completion = await bridge.Completion.ConfigureAwait(false);

        return PasskeyAttempt.Describe(
            ErrorClassOutcomes, completion.ErrorClassName, readResponseJson(completion.Value));
    }

    private static Context? ResolveContext() =>
        (Context?)Platform.CurrentActivity ?? global::Android.App.Application.Context;

    private static Dictionary<string, PasskeyOutcome> BuildErrorClassOutcomes()
    {
        var map = new Dictionary<string, PasskeyOutcome>(StringComparer.Ordinal);

        void Add(Type boundExceptionType, PasskeyOutcome outcome)
        {
            try
            {
                var javaName = Java.Lang.Class.FromType(boundExceptionType)?.Name;
                if (!string.IsNullOrEmpty(javaName))
                {
                    map[javaName] = outcome;
                }
            }
            catch (Java.Lang.Throwable)
            {
            }
        }

        Add(typeof(GetCredentialCancellationException), PasskeyOutcome.Cancelled);
        Add(typeof(CreateCredentialCancellationException), PasskeyOutcome.Cancelled);

        Add(typeof(NoCredentialException), PasskeyOutcome.Unavailable);
        Add(typeof(GetCredentialUnsupportedException), PasskeyOutcome.Unavailable);
        Add(typeof(GetCredentialProviderConfigurationException), PasskeyOutcome.Unavailable);
        Add(typeof(CreateCredentialUnsupportedException), PasskeyOutcome.Unavailable);
        Add(typeof(CreateCredentialProviderConfigurationException), PasskeyOutcome.Unavailable);
        Add(typeof(CreateCredentialNoCreateOptionException), PasskeyOutcome.Unavailable);

        Add(typeof(InvalidStateError), PasskeyOutcome.AlreadyRegistered);

        return map;
    }

    private readonly record struct CredentialCompletion(Java.Lang.Object? Value, string? ErrorClassName);

    private sealed class InlineExecutor : Java.Lang.Object, IExecutor
    {
        public static readonly InlineExecutor Instance = new();

        public void Execute(Java.Lang.IRunnable? command) => command?.Run();
    }

    private sealed class CallbackBridge : Java.Lang.Object, ICredentialManagerCallback
    {
        private static readonly Java.Lang.Class? CreateDomExceptionClass = FindCreateDomExceptionClass();

        private readonly TaskCompletionSource<CredentialCompletion> source =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static Java.Lang.Class? FindCreateDomExceptionClass()
        {
            try
            {
                return Java.Lang.Class.FromType(typeof(CreatePublicKeyCredentialDomException));
            }
            catch (Java.Lang.Throwable)
            {
                return null;
            }
        }

        public Task<CredentialCompletion> Completion => source.Task;

        public void OnResult(Java.Lang.Object? result) =>
            source.TrySetResult(new CredentialCompletion(result, null));

        public void OnError(Java.Lang.Object? error) =>
            source.TrySetResult(new CredentialCompletion(null, DescribeErrorClass(error)));

        private static string DescribeErrorClass(Java.Lang.Object? error)
        {
            if (error is null)
            {
                return PasskeyAttempt.UnknownError;
            }

            try
            {
                return DescribeDomError(error) ?? error.Class?.Name ?? PasskeyAttempt.UnknownError;
            }
            catch (Exception)
            {
                return PasskeyAttempt.UnknownError;
            }
        }

        private static string? DescribeDomError(Java.Lang.Object error)
        {
            try
            {
                if (CreateDomExceptionClass?.IsInstance(error) != true)
                {
                    return null;
                }

                var domErrorName = error.JavaCast<CreatePublicKeyCredentialDomException>()?.DomError?.Class?.Name;
                return string.IsNullOrEmpty(domErrorName) ? null : domErrorName;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
