using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class AuditViewModel(IReeveApiClient apiClient) : ObservableObject
{
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;
    public ObservableCollection<AuditEntryResponse> AuditEntries { get; } = [];

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;

        IsBusy = true;
        StatusMessage = string.Empty;
        try
        {
            var result = await apiClient.GetAuditEntriesAsync(new AuditLogFilter(), cancellationToken);
            AuditEntries.Clear();
            foreach (var item in result)
            {
                AuditEntries.Add(item);
            }
        }
        catch (ApiException exception)
        {
            AuditEntries.Clear();
            StatusMessage = exception.StatusCode == (int)HttpStatusCode.Forbidden
                ? "You do not have permission to view the audit log."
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
