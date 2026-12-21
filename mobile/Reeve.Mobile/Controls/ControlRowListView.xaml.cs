using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Controls;

public partial class ControlRowListView : ContentView
{
    public static readonly BindableProperty RowsProperty = BindableProperty.Create(
        nameof(Rows), typeof(IReadOnlyList<DeviceControlRow>), typeof(ControlRowListView), Array.Empty<DeviceControlRow>());

    private DeviceDetailViewModel? viewModel => BindingContext as DeviceDetailViewModel;

    public ControlRowListView()
    {
        InitializeComponent();
    }

    public IReadOnlyList<DeviceControlRow> Rows
    {
        get => (IReadOnlyList<DeviceControlRow>)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    private async void OnToggleRowTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (viewModel is not null &&
                sender is BindableObject { BindingContext: ToggleControlRow row })
            {
                await viewModel.PressToggleAsync(row);
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control toggle failed: {exception.Message}");
        }
    }

    private async void OnNumberStepDown(object? sender, TappedEventArgs e) => await StepNumberAsync(sender, -1);

    private async void OnNumberStepUp(object? sender, TappedEventArgs e) => await StepNumberAsync(sender, +1);

    private async Task StepNumberAsync(object? sender, int direction)
    {
        try
        {
            if (viewModel is not null &&
                sender is BindableObject { BindingContext: NumberControlRow row })
            {
                await viewModel.StepNumberAsync(row, direction);
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control step failed: {exception.Message}");
        }
    }

    private async void OnEnumOptionTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (viewModel is null ||
                sender is not Element { BindingContext: EnumControlRow.EnumOption option } element)
            {
                return;
            }

            for (var parent = element.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent.BindingContext is EnumControlRow row)
                {
                    await viewModel.PressEnumOptionAsync(row, option.Token);
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Control option failed: {exception.Message}");
        }
    }
}
