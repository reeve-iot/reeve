using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Controls;

public partial class SceneListSheet : ContentView
{
    public SceneListSheet(SceneListSheetViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
