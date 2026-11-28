using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

[QueryProperty(nameof(LogicalDeviceId), "logicalDeviceId")]
public partial class LogicalDeviceDetailPage : ContentPage
{
    private readonly LogicalDeviceDetailViewModel viewModel;
    private string? logicalDeviceId;

    public LogicalDeviceDetailPage()
    {
        InitializeComponent();
        BindingContext = viewModel = ServiceProviderAccessor.GetRequiredService<LogicalDeviceDetailViewModel>();
    }

    public string? LogicalDeviceId
    {
        get => logicalDeviceId;
        set
        {
            logicalDeviceId = Uri.UnescapeDataString(value ?? string.Empty);
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (Guid.TryParse(logicalDeviceId, out var parsedId))
        {
            await viewModel.LoadAsync(parsedId);
        }
    }
}
