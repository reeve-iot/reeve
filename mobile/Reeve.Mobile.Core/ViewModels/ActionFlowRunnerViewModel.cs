using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.ActionFlows;

namespace Reeve.Mobile.Core.ViewModels;

public enum ActionFlowPhase
{
    Idle,

    Working,

    Info,

    Choosing,

    Confirming,

    Retryable,

    Blocked,

    Failed,

    Done,
}

public partial class ActionFlowRunnerViewModel : ObservableObject, IClientValueChooser
{
    public const string ContinueInWebUi = "This step cannot be done in the app. Continue in the Reeve web app on a computer.";
    public const string UpdateTheApp = "This step needs a newer version of the Reeve app. Update the app and try again.";
    public const string WorkingText = "Working on it…";
    public const string FlowExpired = "This took too long and the flow expired. Start it again.";
    public const string Unreachable = "Reeve could not reach your home server. Check your connection and try again.";
    public const string DoneTitle = "Done";
    public const string FailedTitle = "That did not work";
    public const string NotPermitted = "Your account cannot do this.";
    public const string NothingWasSent = "Nothing was sent. Try again when you are ready.";
    public const string StartNotConfirmed = "The action did not start. Try again when you are ready.";
    public const string StepNotSubmitted = "The step was not submitted. Try again when you are ready.";
    public const string StepSubmittedWithoutResult = "The action was submitted, but its result was not returned. Generate any one-time codes again to see them.";

    private const string InfoMessageMode = "InfoMessage";
    private const string PollingMode = "Polling";
    private const string ClientValueMode = "ClientValue";

    private static readonly HashSet<string> WebOnlyModes = new(StringComparer.Ordinal) { "Form", "OAuth2", "Validate" };

    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BusyRetryFor = TimeSpan.FromSeconds(249);

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinimumPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly IReadOnlyDictionary<string, object?> NoAnswers = new Dictionary<string, object?>();

    private readonly IActionFlowApiClient api;
    private readonly ClientValueFulfillerRegistry fulfillers;
    private readonly TimeProvider clock;

    private CancellationTokenSource? lifetime;
    private TaskCompletionSource<int>? awaitedAnswer;
    private string? flowId;
    private int flowOpen;

    public ActionFlowRunnerViewModel(
        IActionFlowApiClient api, ClientValueFulfillerRegistry fulfillers, TimeProvider? timeProvider = null)
    {
        this.api = api;
        this.fulfillers = fulfillers;
        clock = timeProvider ?? TimeProvider.System;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    [NotifyPropertyChangedFor(nameof(ShowsWaiting))]
    [NotifyPropertyChangedFor(nameof(ShowsContinue))]
    [NotifyPropertyChangedFor(nameof(ShowsTryAgain))]
    [NotifyPropertyChangedFor(nameof(ShowsChoices))]
    [NotifyPropertyChangedFor(nameof(ShowsConfirm))]
    [NotifyPropertyChangedFor(nameof(ShowsResult))]
    public partial ActionFlowPhase Phase { get; set; } = ActionFlowPhase.Idle;

    public bool IsWorking => Phase == ActionFlowPhase.Working;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsWaiting))]
    public partial string WaitingMessage { get; set; } = string.Empty;

    public bool ShowsWaiting => IsWorking && WaitingMessage.Length > 0;

    public bool ShowsContinue => Phase == ActionFlowPhase.Info;

    public bool ShowsTryAgain => Phase == ActionFlowPhase.Retryable;

    public bool ShowsChoices => Phase == ActionFlowPhase.Choosing;

    public bool ShowsConfirm => Phase == ActionFlowPhase.Confirming;

    public bool ShowsResult => Phase == ActionFlowPhase.Done;

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Notice { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AcceptText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CancelText { get; set; } = string.Empty;
    public ObservableCollection<ClientValueChoice> Choices { get; } = [];

    public ObservableCollection<string> ResultLines { get; } = [];

    public bool WasForbidden { get; private set; }

    public async Task RunAsync(ActionFlowEntry entry)
    {
        var source = new CancellationTokenSource();
        lifetime = source;
        var ct = source.Token;
        try
        {
            Phase = ActionFlowPhase.Working;
            Title = entry.Label;
            Message = WorkingText;

            var started = await api.StartAsync(entry.InstanceId, entry.ActionId, ct);
            flowId = started.FlowId;
            Interlocked.Exchange(ref flowOpen, 1);

            if (ct.IsCancellationRequested)
            {
                await AbortOpenFlowAsync();
                return;
            }

            await DriveAsync(started.Step, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Fail(Unreachable);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Forbidden && flowId is null)
        {
            WasForbidden = true;
            Fail(NotPermitted);
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            Fail(StartNotConfirmed);
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException)
        {
            Fail(exception is ApiException failure ? failure.Message : Unreachable);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await AbortOpenFlowAsync();
            Fail(Unreachable);
        }
        catch (Exception)
        {
            await AbortOpenFlowAsync();
        }
    }

    public async Task LeaveAsync()
    {
        var source = Interlocked.Exchange(ref lifetime, null);
        if (source is not null)
        {
            await source.CancelAsync();
            source.Dispose();
        }

        awaitedAnswer?.TrySetCanceled(CancellationToken.None);
        ResultLines.Clear();
        await AbortOpenFlowAsync();
    }

    private async Task DriveAsync(ConfigFlowStepDto firstStep, CancellationToken ct)
    {
        var step = firstStep;
        while (true)
        {
            ConfigFlowSubmitResponse? response = step.Mode switch
            {
                InfoMessageMode => await RunInfoAsync(step, ct),
                PollingMode => await RunPollingAsync(step, ct),
                ClientValueMode => await RunClientValueAsync(step, ct),
                var mode when WebOnlyModes.Contains(mode) => await BlockAsync(ContinueInWebUi),
                _ => await BlockAsync(UpdateTheApp),
            };

            if (response is null)
            {
                return;
            }

            if (response.Error)
            {
                Interlocked.Exchange(ref flowOpen, 0);
                Fail(response.Message ?? FailedTitle);
                return;
            }

            if (response.Done)
            {
                Interlocked.Exchange(ref flowOpen, 0);
                ShowResult(response.ActionResult);
                return;
            }

            if (response.Step is { } next)
            {
                step = next;
                Notice = string.Empty;
                continue;
            }

            if (!response.Retry)
            {
                await BlockAsync(UpdateTheApp);
                return;
            }

            Notice = response.Message ?? string.Empty;
        }
    }

    private async Task<ConfigFlowSubmitResponse?> RunInfoAsync(ConfigFlowStepDto step, CancellationToken ct)
    {
        Show(ActionFlowPhase.Info, step.Title, step.Description ?? string.Empty);
        AcceptText = "Continue";
        await AwaitUserAsync(ct);
        return await SubmitAsync(step.Id, NoAnswers, ct);
    }

    private async Task<ConfigFlowSubmitResponse?> RunPollingAsync(ConfigFlowStepDto step, CancellationToken ct)
    {
        Show(ActionFlowPhase.Working, step.Title, step.Description ?? WorkingText);
        var interval = TimeSpan.FromMilliseconds(step.PollIntervalMs ?? DefaultPollInterval.TotalMilliseconds);
        while (true)
        {
            await Task.Delay(Max(interval, MinimumPollInterval), clock, ct);
            var response = await SubmitAsync(step.Id, NoAnswers, ct);
            if (response is not { Poll: true })
            {
                return response;
            }

            interval = response.PollIntervalMs is { } next ? TimeSpan.FromMilliseconds(next) : interval;
        }
    }

    private async Task<ConfigFlowSubmitResponse?> RunClientValueAsync(ConfigFlowStepDto step, CancellationToken ct)
    {
        var fulfiller = fulfillers.Find(step.ClientValueKind);
        if (fulfiller is null)
        {
            return await BlockAsync(UpdateTheApp);
        }

        var request = new ClientValueRequest(
            step.ClientValueKind!, step.Title, step.ClientValueHints ?? new Dictionary<string, string>());

        while (true)
        {
            if (Notice.Length > 0)
            {
                await WaitForRetryAsync(step.Title, Notice, ct);
            }

            Show(ActionFlowPhase.Working, step.Title, step.Description ?? WorkingText);
            WaitingMessage = fulfiller.WaitingText ?? string.Empty;
            ClientValueOutcome outcome;
            try
            {
                outcome = await fulfiller.FulfilAsync(request, this, ct);
            }
            finally
            {
                WaitingMessage = string.Empty;
            }

            switch (outcome.Kind)
            {
                case ClientValueOutcomeKind.Supplied:
                    Show(ActionFlowPhase.Working, step.Title, WorkingText);
                    return await SubmitAsync(step.Id, new Dictionary<string, object?> { ["value"] = outcome.Value }, ct);

                case ClientValueOutcomeKind.NothingToOffer:
                    return await BlockAsync(outcome.Message ?? ContinueInWebUi);

                default:
                    await WaitForRetryAsync(step.Title, outcome.Message ?? NothingWasSent, ct);
                    break;
            }
        }
    }

    private async Task WaitForRetryAsync(string stepTitle, string text, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        awaitedAnswer = answer;
        Notice = string.Empty;
        Show(ActionFlowPhase.Retryable, stepTitle, text);
        AcceptText = "Try again";
        using var registration = ct.Register(() => answer.TrySetCanceled(ct));
        await answer.Task;
    }

    private async Task<ConfigFlowSubmitResponse?> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return await SubmitWhileBusyAsync(stepId, answers, ct);
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Gone)
        {
            Interlocked.Exchange(ref flowOpen, 0);
            Fail(FlowExpired);
            return null;
        }
        catch (WriteRefusedException)
        {
            return new ConfigFlowSubmitResponse { Retry = true, Message = StepNotSubmitted };
        }
        catch (WriteUnconfirmedException)
        {
            Interlocked.Exchange(ref flowOpen, 0);
            Show(ActionFlowPhase.Done, Title, StepSubmittedWithoutResult);
            return null;
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException or TaskCanceledException
            && !ct.IsCancellationRequested)
        {
            Fail(exception is ApiException failure ? failure.Message : Unreachable);
            return null;
        }
    }

    private async Task<ConfigFlowSubmitResponse> SubmitWhileBusyAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, CancellationToken ct)
    {
        var giveUpAt = clock.GetUtcNow() + BusyRetryFor;
        while (true)
        {
            try
            {
                return await api.SubmitAsync(flowId!, stepId, answers, ct);
            }
            catch (ApiException exception) when (
                exception.ErrorCode is ConfigFlowErrorCodes.FlowOwnerBusy or ConfigFlowErrorCodes.PluginTypeNotLoaded
                && clock.GetUtcNow() < giveUpAt)
            {
                await Task.Delay(BusyRetryDelay, clock, ct);
            }
        }
    }

    private async Task<ConfigFlowSubmitResponse?> BlockAsync(string text)
    {
        Show(ActionFlowPhase.Blocked, Title, text);
        await AbortOpenFlowAsync();
        return null;
    }

    private async Task AbortOpenFlowAsync()
    {
        if (Interlocked.Exchange(ref flowOpen, 0) == 0 || flowId is null)
        {
            return;
        }

        try
        {
            await api.AbortAsync(flowId, CancellationToken.None);
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException or TaskCanceledException)
        {
        }
    }

    private void Show(ActionFlowPhase next, string heading, string text)
    {
        Phase = next;
        Title = heading;
        Message = text;
        AcceptText = string.Empty;
        CancelText = string.Empty;
        Choices.Clear();
    }

    private void Fail(string text) => Show(ActionFlowPhase.Failed, FailedTitle, text);

    private void ShowResult(IReadOnlyDictionary<string, object?>? result)
    {
        Show(ActionFlowPhase.Done, DoneTitle, string.Empty);
        ResultLines.Clear();
        foreach (var (key, value) in result ?? new Dictionary<string, object?>())
        {
            var text = value is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : value?.ToString();
            ResultLines.Add($"{key}: {text}");
        }
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left >= right ? left : right;

    private async Task<int> AwaitUserAsync(CancellationToken ct)
    {
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        awaitedAnswer = answer;
        await using var registration = ct.Register(() => answer.TrySetCanceled(ct));
        return await answer.Task;
    }

    private void Answer(ActionFlowPhase expected, int value)
    {
        if (Phase == expected)
        {
            awaitedAnswer?.TrySetResult(value);
        }
    }

    [RelayCommand]
    private void Continue() => Answer(ActionFlowPhase.Info, 1);

    [RelayCommand]
    private void TryAgain() => Answer(ActionFlowPhase.Retryable, 1);

    [RelayCommand]
    private void Pick(int index) => Answer(ActionFlowPhase.Choosing, index);

    [RelayCommand]
    private void Accept() => Answer(ActionFlowPhase.Confirming, 1);

    [RelayCommand]
    private void Decline()
    {
        Answer(ActionFlowPhase.Choosing, -1);
        Answer(ActionFlowPhase.Confirming, 0);
    }

    async Task<int?> IClientValueChooser.PickAsync(
        string title, string message, IReadOnlyList<ClientValueChoice> choices, CancellationToken ct)
    {
        Show(ActionFlowPhase.Choosing, title, message);
        foreach (var choice in choices)
        {
            Choices.Add(choice);
        }

        CancelText = "Cancel";
        var picked = await AwaitUserAsync(ct);
        return picked < 0 ? null : picked;
    }

    async Task<bool> IClientValueChooser.ConfirmAsync(
        string title, string message, string accept, string cancel, CancellationToken ct)
    {
        Show(ActionFlowPhase.Confirming, title, message);
        AcceptText = accept;
        CancelText = cancel;
        return await AwaitUserAsync(ct) == 1;
    }
}
