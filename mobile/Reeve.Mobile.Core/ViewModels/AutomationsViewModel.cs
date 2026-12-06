using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class AutomationsViewModel(IReeveApiClient apiClient) : ObservableObject
{
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;
    public ObservableCollection<AutomationSummaryResponse> Automations { get; } = [];

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;

        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            var result = await apiClient.GetAutomationsAsync(cancellationToken);
            Automations.Clear();
            foreach (var item in result)
            {
                Automations.Add(item);
            }
        }
        catch (ApiException exception)
        {
            Automations.Clear();
            StatusMessage = exception.StatusCode == (int)HttpStatusCode.Forbidden
                ? "You do not have permission to view automations."
                : exception.Message;
        }
        catch (HttpRequestException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "The request timed out. Pull to refresh to try again.";
        }
        catch (JsonException)
        {
            StatusMessage = "The server returned data in an unexpected format. Pull to refresh to try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
