using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Controls;

public partial class SceneSlotSheet : ContentView
{
    public SceneSlotSheet(SceneSlotPickerViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
