using System.ComponentModel;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Controls;

public partial class SheetHeaderView : ContentView
{
    private DeviceDetailViewModel? viewModel;

    public SheetHeaderView()
    {
        InitializeComponent();
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        viewModel = BindingContext as DeviceDetailViewModel;

        if (viewModel is not null)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        ApplyIcon();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceDetailViewModel.Header))
        {
            ApplyIcon();
        }
    }

    private void ApplyIcon()
    {
        if (viewModel?.Header is { } header)
        {
            ChipIcon.Data = SheetIconLookup.Find(header.IconKey);
        }
    }
}
