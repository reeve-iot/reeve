using System.ComponentModel;
using System.Runtime.Versioning;
using Android.Content;
using Android.Graphics.Drawables;
using Java.Util.Concurrent;
using Java.Util.Functions;
using Reeve.Mobile.Controls;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;
using Reeve.Mobile.Platforms.Android;

namespace Reeve.Mobile.Pages;

public partial class SettingsPage : ContentPage, ISheetPage
{
	private readonly SettingsViewModel viewModel;

	public SettingsPage(SettingsViewModel viewModel)
	{
		InitializeComponent();
		BindingContext = this.viewModel = viewModel;
		this.viewModel.PropertyChanged += OnViewModelPropertyChanged;

		this.viewModel.AttachQuickSettingsTileInstaller(new SystemQuickSettingsTileInstaller());

		this.viewModel.SceneSlotsOverviewRequested += ShowSceneSlotsOverview;
		this.viewModel.SceneSlotPickerRequested += OnSceneSlotPickerRequested;
	}

	SheetLayer ISheetPage.Sheets => SheetOverlay;

	protected override bool OnBackButtonPressed()
	{
		if (SheetOverlay.IsOpen)
		{
			SheetOverlay.Close();
			return true;
		}

		return base.OnBackButtonPressed();
	}

	private void ShowSceneSlotsOverview()
	{
		if (ShellHostPage.Current is { } host)
		{
			host.ShowSheet(new SceneSlotsOverviewSheet(viewModel));
		}
	}

	private void OnSceneSlotPickerRequested(SceneSlotPickerViewModel picker)
	{
		var host = ShellHostPage.Current;
		if (host is null)
		{
			return;
		}

		picker.Closed = ShowSceneSlotsOverview;
		host.ShowSheet(new SceneSlotSheet(picker));
	}

	private void OnPrivacyTapped(object? sender, TappedEventArgs e) => PrivacyPolicy.Open();

	private void OnLicencesTapped(object? sender, TappedEventArgs e)
	{
		if (ShellHostPage.Current is { } host)
		{
			host.ShowSheet(new LicencesSheet(() => host.CloseSheet()));
		}
	}

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await viewModel.InitializeAsync();
        AppThemeMapping.Apply(viewModel.ThemePreference);
    }

    protected override void OnDisappearing()
    {
        viewModel.Deactivate();
        base.OnDisappearing();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.ThemePreference))
        {
            AppThemeMapping.Apply(viewModel.ThemePreference);
        }
    }

    private void OnSystemSegmentTapped(object? sender, TappedEventArgs e) => viewModel.ThemePreference = AppThemePreference.System;

    private void OnDarkSegmentTapped(object? sender, TappedEventArgs e) => viewModel.ThemePreference = AppThemePreference.Dark;

    private void OnLightSegmentTapped(object? sender, TappedEventArgs e) => viewModel.ThemePreference = AppThemePreference.Light;

    private async void OnCopyServerAddressTapped(object? sender, TappedEventArgs e)
    {
        var address = viewModel.ServerAddress;
        if (!string.IsNullOrWhiteSpace(address))
        {
            await Clipboard.Default.SetTextAsync(address);
        }
    }

}

internal sealed class SystemQuickSettingsTileInstaller : IQuickSettingsTileInstaller
{
	private const int TileAlreadyAdded = 1;
	private const int TileAdded = 2;

	private static readonly TimeSpan AddTileRequestTimeout = TimeSpan.FromSeconds(120);

	public Task<bool> RequestAddOnceAsync()
	{
		if (!OperatingSystem.IsAndroidVersionAtLeast(33))
		{
			return Task.FromResult(false);
		}

		try
		{
			return RequestAddTiramisuAsync();
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine($"SystemQuickSettingsTileInstaller: add-tile request failed — {ex.GetType().Name}: {ex.Message}");
			return Task.FromResult(false);
		}
	}

	[SupportedOSPlatform("android33.0")]
	private static Task<bool> RequestAddTiramisuAsync()
	{
		var context = global::Android.App.Application.Context;
		if (context.GetSystemService(Context.StatusBarService) is not global::Android.App.StatusBarManager statusBar)
		{
			return Task.FromResult(false);
		}

		var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		var deadline = new CancellationTokenSource(AddTileRequestTimeout);
		var expiry = deadline.Token.Register(
			static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
			completion);

		completion.Task.ContinueWith(
			static (_, state) =>
			{
				var (registration, timer) = ((CancellationTokenRegistration, CancellationTokenSource))state!;
				registration.Dispose();
				timer.Dispose();
			},
			(expiry, deadline),
			TaskScheduler.Default);

		statusBar.RequestAddTileService(
			new ComponentName(context, Java.Lang.Class.FromType(typeof(ReeveSceneTile1))),
			ReeveSceneTileServiceBase.Slot1Label,
			Icon.CreateWithResource(context, Resource.Drawable.ic_light),
			new InlineExecutor(),
			new AddTileResultConsumer(completion));

		return completion.Task;
	}

	private sealed class InlineExecutor : Java.Lang.Object, IExecutor
	{
		public void Execute(Java.Lang.IRunnable? command) => command?.Run();
	}

	private sealed class AddTileResultConsumer : Java.Lang.Object, IConsumer
	{
		private readonly TaskCompletionSource<bool> completion;

		public AddTileResultConsumer(TaskCompletionSource<bool> completion) => this.completion = completion;

		public void Accept(Java.Lang.Object? result)
		{
			var code = result is Java.Lang.Integer boxed ? boxed.IntValue() : 0;
			completion.TrySetResult(code is TileAdded or TileAlreadyAdded);
		}
	}
}
