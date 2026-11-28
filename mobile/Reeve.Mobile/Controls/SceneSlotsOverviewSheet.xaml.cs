using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Controls;

public partial class SceneSlotsOverviewSheet : ContentView
{
    public SceneSlotsOverviewSheet(SettingsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
