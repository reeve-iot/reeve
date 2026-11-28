using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Controls;

public partial class MoveToRoomSheet : ContentView
{
    public MoveToRoomSheet(MoveToRoomViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
