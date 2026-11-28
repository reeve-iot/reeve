using System.Windows.Input;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Controls;

using Application = Microsoft.Maui.Controls.Application;

public partial class DeviceTile : ContentView
{
    public static readonly BindableProperty TileStateProperty = BindableProperty.Create(
        nameof(TileState),
        typeof(DeviceTileState),
        typeof(DeviceTile),
        defaultValue: null);

    public static readonly BindableProperty TappedCommandProperty = BindableProperty.Create(
        nameof(TappedCommand),
        typeof(ICommand),
        typeof(DeviceTile),
        defaultValue: null);

    public static readonly BindableProperty ToggleCommandProperty = BindableProperty.Create(
        nameof(ToggleCommand),
        typeof(ICommand),
        typeof(DeviceTile),
        defaultValue: null);

    public static readonly BindableProperty ChevronCommandProperty = BindableProperty.Create(
        nameof(ChevronCommand),
        typeof(ICommand),
        typeof(DeviceTile),
        defaultValue: null);

    public DeviceTileState? TileState
    {
        get => (DeviceTileState?)GetValue(TileStateProperty);
        set => SetValue(TileStateProperty, value);
    }

    public ICommand? TappedCommand
    {
        get => (ICommand?)GetValue(TappedCommandProperty);
        set => SetValue(TappedCommandProperty, value);
    }

    public ICommand? ToggleCommand
    {
        get => (ICommand?)GetValue(ToggleCommandProperty);
        set => SetValue(ToggleCommandProperty, value);
    }

    public ICommand? ChevronCommand
    {
        get => (ICommand?)GetValue(ChevronCommandProperty);
        set => SetValue(ChevronCommandProperty, value);
    }

    private CameraTileStill? tileStill;

    public DeviceTile()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (Services?.GetService<ISettingsService>() is { } settings)
            {
                settings.AutoPreviewCamerasChanged -= OnAutoPreviewChanged;
                settings.AutoPreviewCamerasChanged += OnAutoPreviewChanged;
            }

            BindStill();
        };
        Unloaded += (_, _) =>
        {
            if (Services?.GetService<ISettingsService>() is { } settings)
            {
                settings.AutoPreviewCamerasChanged -= OnAutoPreviewChanged;
            }

            tileStill?.Release();
        };
    }

    private void OnAutoPreviewChanged() => Dispatcher.Dispatch(() => tileStill?.Rebind());

    public CameraTileStill? TileStill => tileStill;

    private static IServiceProvider? Services => Application.Current?.Handler?.MauiContext?.Services;

    private void BindStill()
    {
        var state = TileState;
        if (tileStill is null)
        {
            if (state?.WantsStill != true || Services?.GetService<ICameraStills>() is not { } stills
                || Services.GetService<ISettingsService>() is not { } settings
                || Services.GetService<CameraPreviewRequests>() is not { } requests)
            {
                return;
            }

            tileStill = new CameraTileStill(stills, settings, requests);
            OnPropertyChanged(nameof(TileStill));
        }

        tileStill.Bind(state);
    }

    public bool ShowsSwitch => TileState?.CanToggle == true && ToggleCommand is not null;

    protected override void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName is nameof(TileState) or nameof(ToggleCommand))
        {
            OnPropertyChanged(nameof(ShowsSwitch));
        }

        if (propertyName is nameof(TileState))
        {
            BindStill();
        }
    }

    private object? RouteParameter => TileState?.DeviceId;

    private void OnTileTapped(object? sender, TappedEventArgs e) => Invoke(TappedCommand);

    private void Invoke(ICommand? command)
    {
        var parameter = RouteParameter;
        if (command?.CanExecute(parameter) == true)
        {
            command.Execute(parameter);
        }
    }
}
