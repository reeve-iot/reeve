using Android.App;
using Android.Content;
using Android.Gms.Extensions;
using Android.Gms.ThreadNetwork;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidThreadCredentialsBoundary : IThreadCredentialsBoundary
{
    private const string LogTag = "ReeveThread";

    private const long QueryTimeoutMillis = 10_000;
    private static readonly TimeSpan IsPreferredTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AddCredentialsTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(15);

    public async Task AddCredentialsAsync(string borderAgentId, string operationalDatasetTlv, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var client = ThreadNetwork.GetNetworkClient(CurrentContext());

        var borderAgent = ThreadBorderAgent.NewBuilder(Convert.FromHexString(borderAgentId)).Build();
        var credentials = ThreadNetworkCredentials.FromActiveOperationalDataset(Convert.FromHexString(operationalDatasetTlv));

        await BoundedWait.AwaitAsync(client.AddCredentials(borderAgent, credentials).AsAsync(), AddCredentialsTimeout, TimeProvider.System, ct);
    }

    public bool IsConsentShowing => ThreadConsentCoordinator.Lifetime.IsShowing;

    public void Note(string message) => global::Android.Util.Log.Info(LogTag, message);

    public Task<ThreadCredentialsResult> GetAllActiveCredentialsAsync(CancellationToken ct = default) =>
        AskWithConsentAsync(
            "getAllActiveCredentials",
            client => client.GetAllActiveCredentials(GetAllActiveCredentialsRequest.NewBuilder().SetTimeoutMillis(QueryTimeoutMillis).Build()),
            data => ThreadNetworkCredentials.ParseListFromIntentSenderResultData(data!),
            ThreadCredentialsResult.Failed,
            ct);

    public Task<ThreadCredentialsResult> GetPreferredCredentialsAsync(CancellationToken ct = default) =>
        AskWithConsentAsync(
            "getPreferredCredentials",
            client => client.GetPreferredCredentials(),
            data => ThreadNetworkCredentials.FromIntentSenderResultData(data!) is { } one ? [one] : [],
            ThreadCredentialsResult.Ok([]),
            ct);

    public async Task<ThreadPreferredMatch> IsPreferredAsync(string operationalDatasetTlv, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var client = ThreadNetwork.GetNetworkClient(CurrentContext());
            var credentials = ThreadNetworkCredentials.FromActiveOperationalDataset(Convert.FromHexString(operationalDatasetTlv));
            var query = client.IsPreferredCredentials(credentials).AsAsync<Java.Lang.Integer>();

            var answer = (int)await BoundedWait.AwaitAsync(query, IsPreferredTimeout, TimeProvider.System, ct);
            return answer switch
            {
                IsPreferredCredentialsResult.PreferredCredentialsMatched => ThreadPreferredMatch.Matched,
                IsPreferredCredentialsResult.PreferredCredentialsNotMatched => ThreadPreferredMatch.NotMatched,
                IsPreferredCredentialsResult.PreferredCredentialsNotFound => ThreadPreferredMatch.NotFound,
                _ => ThreadPreferredMatch.Unknown,
            };
        }
        catch (TimeoutException)
        {
            LogFailure("isPreferredCredentials", "timed out");
            return ThreadPreferredMatch.Unknown;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure("isPreferredCredentials", Describe(ex));
            return ThreadPreferredMatch.Unknown;
        }
    }

    private static async Task<ThreadCredentialsResult> AskWithConsentAsync(
        string step,
        Func<IThreadNetworkClient, global::Android.Gms.Tasks.Task> ask,
        Func<Intent?, IEnumerable<ThreadNetworkCredentials>?> parse,
        ThreadCredentialsResult whenNoIntentSender,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var activity = Platform.CurrentActivity;
        if (activity is null)
        {
            LogInfo(step, "no current activity");
            return ThreadCredentialsResult.Failed;
        }

        if (ThreadConsentCoordinator.Lifetime.Begin(ct) is not { } consent)
        {
            LogInfo(step, "a consent screen is still open, not asking again");
            return ThreadCredentialsResult.Busy;
        }

        try
        {
            var client = ThreadNetwork.GetNetworkClient(activity);
            LogInfo(step, "call issued");
            var answer = await BoundedWait.AwaitAsync(ask(client).AsAsync<IntentSenderResult>(), AskTimeout, TimeProvider.System, ct);
            var sender = answer?.IntentSender;
            LogInfo(step, $"task completed, result {answer?.GetType().Name ?? "null"}, intentSender {(sender is null ? "absent" : "present")}");
            if (sender is null)
            {
                return whenNoIntentSender;
            }

            ct.ThrowIfCancellationRequested();
            var launcher = Platform.CurrentActivity as MainActivity ?? activity as MainActivity;
            if (launcher is null || !ThreadConsentCoordinator.Lifetime.TryLaunch(consent, launcher, launcher.IsFinishing || launcher.IsDestroyed))
            {
                ct.ThrowIfCancellationRequested();
                if (consent.Answer.IsCanceled)
                {
                    throw new OperationCanceledException();
                }

                LogInfo(step, "no activity to show the consent screen from");
                return ThreadCredentialsResult.Failed;
            }

            try
            {
                launcher.StartIntentSenderForResult(sender, consent.Code, null, 0, 0, 0);
            }
            catch
            {
                ThreadConsentCoordinator.Lifetime.LaunchFailed(consent);
                throw;
            }

            LogInfo(step, "consent launched");
            var ended = await consent.Answer;
            if (ended.Kind == ConsentAnswerKind.Abandoned)
            {
                LogInfo(step, "the activity that launched the consent screen is gone");
                return ThreadCredentialsResult.Declined;
            }

            var (resultCode, data) = ((Result)ended.ResultCode, ended.Data);
            LogInfo(step, $"activity result {resultCode}");

            if (resultCode == Result.Canceled)
            {
                return ThreadCredentialsResult.Declined;
            }

            if (resultCode != Result.Ok)
            {
                return ThreadCredentialsResult.Failed;
            }

            var networks = (parse(data) ?? [])
                .Select(credentials => new ThreadNetworkInfo(
                    credentials.NetworkName ?? string.Empty,
                    Convert.ToHexString(credentials.GetExtendedPanId() ?? []),
                    Convert.ToHexString(credentials.GetActiveOperationalDataset() ?? [])))
                .Where(network => network.ExtendedPanId.Length > 0 && network.OperationalDatasetTlv.Length > 0)
                .ToList();
            LogInfo(step, $"{networks.Count} credentials returned: {string.Join("; ", networks.Select(n => $"{n.NetworkName} {n.ExtendedPanId}"))}");
            return ThreadCredentialsResult.Ok(networks);
        }
        catch (OperationCanceledException)
        {
            LogInfo(step, "abandoned, the user left");
            throw;
        }
        catch (Exception ex)
        {
            LogFailure(step, Describe(ex));
            return ThreadCredentialsResult.Failed;
        }
        finally
        {
            ThreadConsentCoordinator.Lifetime.Release(consent);
        }
    }

    private static string Describe(Exception ex)
    {
        var status = (ex as global::Android.Gms.Common.Apis.ApiException ?? ex.InnerException as global::Android.Gms.Common.Apis.ApiException)?.StatusCode;
        return status is { } code ? $"{ex.GetType().Name}, status {code}" : ex.GetType().Name;
    }

    private static void LogInfo(string step, string message) =>
        global::Android.Util.Log.Info(LogTag, $"{step}: {message}");

    private static void LogFailure(string step, string reason) =>
        global::Android.Util.Log.Warn(LogTag, $"{step}: failed, {reason}");

    private static Context CurrentContext() => (Context?)Platform.CurrentActivity ?? global::Android.App.Application.Context;
}

internal static class ThreadConsentCoordinator
{
    public static ConsentLifetime<Intent> Lifetime { get; } = new(0x7A00);

    public static bool TryComplete(int requestCode, Result resultCode, Intent? data) =>
        Lifetime.Deliver(requestCode, (int)resultCode, data);
}
