using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class LocationViewModel(
    IReeveApiClient apiClient,
    IInstallationIdProvider? installationIdProvider = null) : ObservableObject
{
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastUpdatedDisplay))]
    public partial UserLocationResponse? MyLatestLocation { get; set; }

    public string LastUpdatedDisplay =>
        MyLatestLocation is null
            ? string.Empty
            : $"Last updated: {MyLatestLocation.RecordedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

    public ObservableCollection<UserLocationResponse> History { get; } = [];

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;

        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            var installationId = installationIdProvider is null
                ? null
                : await installationIdProvider.GetAsync(cancellationToken);

            MyLatestLocation = await apiClient.GetMyLatestLocationAsync(
                reporterLabel: installationId,
                cancellationToken: cancellationToken);
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.NotFound)
        {
            MyLatestLocation = null;
            StatusMessage = string.Empty;
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
