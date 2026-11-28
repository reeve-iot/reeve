using Reeve.Mobile.Controls;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class HomePage : ContentPage
{
    private readonly HomeDashboardViewModel viewModel;

    public HomePage(HomeDashboardViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = this.viewModel = viewModel;
        this.viewModel.AllScenesRequested += OnAllScenesRequested;
    }

    private void OnAllScenesRequested(SceneListSheetViewModel scenes)
    {
        var host = ShellHostPage.Current;
        if (host is null)
        {
            return;
        }

        scenes.Closed = () => host.CloseSheet();
        host.ShowSheet(new SceneListSheet(scenes));
    }
}
