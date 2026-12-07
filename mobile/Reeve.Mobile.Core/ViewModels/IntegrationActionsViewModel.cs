using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.ActionFlows;

namespace Reeve.Mobile.Core.ViewModels;

public enum IntegrationActionsPhase
{
    Loading,

    Listed,

    NotPermitted,

    Unavailable,

    Running,
}

public partial class IntegrationActionsViewModel : ObservableObject
{
    public const string Headline = "Integration actions";
    public const string Intro = "Some integration setups need something only this phone has. They are listed here.";
    public const string EmptyText = "None of your integrations has anything for this phone to do right now.";
    public const string NotPermittedText = "Your account cannot manage integrations. Ask whoever set up your house.";
    public const string BackLabel = "Back";
    public const string CloseLabel = "Close";
    public const string RetryLabel = "Try again";
    public const string LoadingText = "Reading your integrations…";
    public const string UnavailableText = "Reeve could not read your integrations. Check your connection and try again.";

    private readonly IActionFlowApiClient api;
    private readonly ClientValueFulfillerRegistry fulfillers;
    private readonly IAppNavigator navigator;
    private readonly TimeProvider? clock;

    public IntegrationActionsViewModel(
        IActionFlowApiClient api,
        ClientValueFulfillerRegistry fulfillers,
        IAppNavigator navigator,
        TimeProvider? timeProvider = null)
    {
        this.api = api;
        this.fulfillers = fulfillers;
        this.navigator = navigator;
        clock = timeProvider;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsRunner))]
    [NotifyPropertyChangedFor(nameof(ShowsList))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(ShowsStatus))]
    [NotifyPropertyChangedFor(nameof(ShowsRetry))]
    public partial IntegrationActionsPhase Phase { get; set; } = IntegrationActionsPhase.Loading;

    public bool ShowsList => Phase != IntegrationActionsPhase.Running;

    public string StatusText => Phase switch
    {
        IntegrationActionsPhase.Loading => LoadingText,
        IntegrationActionsPhase.NotPermitted => NotPermittedText,
        IntegrationActionsPhase.Unavailable => UnavailableText,
        IntegrationActionsPhase.Listed when Entries.Count == 0 => EmptyText,
        _ => string.Empty,
    };

    public bool ShowsStatus => StatusText.Length > 0;

    public bool ShowsRetry => Phase == IntegrationActionsPhase.Unavailable;

    [ObservableProperty]
    public partial ActionFlowRunnerViewModel? Runner { get; set; }

    public bool ShowsRunner => Phase == IntegrationActionsPhase.Running;

    public ObservableCollection<ActionFlowEntry> Entries { get; } = [];

    public bool EntriesEnabled => !reading;

    private bool reading;

    private void SetReading(bool value)
    {
        reading = value;
        OnPropertyChanged(nameof(EntriesEnabled));
        OnPropertyChanged(nameof(EntriesOpacity));
    }

    public double EntriesOpacity => EntriesEnabled ? 1.0 : 0.5;

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (Phase == IntegrationActionsPhase.Running)
        {
            return;
        }

        Phase = IntegrationActionsPhase.Loading;
        SetReading(true);
        try
        {
            var instances = await api.GetInstancesAsync();
            if (Phase == IntegrationActionsPhase.Running)
            {
                return;
            }

            Entries.Clear();
            foreach (var entry in ActionFlowCatalog.Derive(instances, fulfillers))
            {
                Entries.Add(entry);
            }

            Phase = IntegrationActionsPhase.Listed;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ShowsStatus));
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Forbidden)
        {
            if (Phase != IntegrationActionsPhase.Running)
            {
                Entries.Clear();
                Phase = IntegrationActionsPhase.NotPermitted;
            }
        }
        catch (Exception)
        {
            if (Phase != IntegrationActionsPhase.Running)
            {
                Entries.Clear();
                Phase = IntegrationActionsPhase.Unavailable;
            }
        }
        finally
        {
            SetReading(false);
        }
    }

    [RelayCommand]
    public async Task RunAsync(ActionFlowEntry entry)
    {
        if (Phase == IntegrationActionsPhase.Running || reading)
        {
            return;
        }

        var running = new ActionFlowRunnerViewModel(api, fulfillers, clock);
        Runner = running;
        Phase = IntegrationActionsPhase.Running;
        await running.RunAsync(entry);

        if (running.WasForbidden)
        {
            await ReleaseRunnerAsync();
            Entries.Clear();
            Phase = IntegrationActionsPhase.NotPermitted;
        }
    }

    [RelayCommand]
    public async Task CloseRunnerAsync()
    {
        var wasRunning = Phase == IntegrationActionsPhase.Running;
        await ReleaseRunnerAsync();
        if (wasRunning)
        {
            await LoadAsync();
        }
    }

    private async Task ReleaseRunnerAsync()
    {
        var closing = Runner;
        Runner = null;
        if (closing is not null)
        {
            await closing.LeaveAsync();
        }

        if (Phase == IntegrationActionsPhase.Running)
        {
            Phase = IntegrationActionsPhase.Listed;
        }
    }

    [RelayCommand]
    public async Task LeaveAsync()
    {
        await ReleaseRunnerAsync();
        await navigator.GoBackAsync();
    }

    public Task DeactivateAsync() => fulfillers.IsPlatformPromptShowing ? Task.CompletedTask : ReleaseRunnerAsync();
}
