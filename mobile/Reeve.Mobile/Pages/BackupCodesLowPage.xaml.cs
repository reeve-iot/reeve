using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

public partial class BackupCodesLowPage : ContentPage
{
    public BackupCodesLowPage()
    {
        InitializeComponent();
        BindingContext = ServiceProviderAccessor.GetRequiredService<BackupCodesLowViewModel>();
    }
}
