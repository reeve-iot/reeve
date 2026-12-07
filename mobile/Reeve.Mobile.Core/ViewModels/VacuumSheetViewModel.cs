using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels;

public sealed partial class VacuumAreaChip(string token, string name, bool isUnnamed) : ObservableObject
{
    public string Token { get; } = token;

    [ObservableProperty]
    public partial string Name { get; set; } = name;

    [ObservableProperty]
    private bool isUnnamed = isUnnamed;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed partial class VacuumChoiceChip(string token, string display) : ObservableObject
{
    public string Token { get; } = token;

    public string Display { get; } = display;

    [ObservableProperty]
    private bool isSelected;
}

public sealed partial class VacuumSheetViewModel : ObservableObject
{
    private readonly Func<DeviceCommandValue, Task<bool>> send;

    private bool choiceIsLocal;

    public VacuumSheetViewModel(Func<DeviceCommandValue, Task<bool>> send)
    {
        this.send = send;
    }

    public VacuumSheet Sheet { get; private set; } = VacuumSheet.None;

    public IReadOnlyList<VacuumAreaChip> AreaChips { get; private set; } = [];

    public IReadOnlyList<VacuumChoiceChip> ChoiceChips { get; private set; } = [];

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public int SelectedCount => AreaChips.Count(chip => chip.IsSelected);

    public string PrimaryText => VacuumCopy.CleanText(Sheet.AreasSelectable, SelectedCount);

    public string AreasHeading => VacuumCopy.AreasHeading(Sheet.AreasSelectable);

    public string SelectedText => VacuumCopy.SelectedText(SelectedCount);

    public bool HasAreas => Sheet.HasAreas;

    public bool AreasEnabled => Sheet.AreasSelectable && !IsBusy;

    public bool HasBattery => Sheet.BatteryText is not null;

    public bool HasCurrentArea => Sheet.CurrentAreaText is not null;

    public bool HasChoices => ChoiceChips.Count > 0;

    public bool ChoicesEnabled => Sheet.CanChoose && !IsBusy;

    public bool HasExtras => Sheet.Extras.Count > 0;

    public bool ShowPrimary => Sheet.Shows(VacuumCommandTokens.Start);

    public bool PrimaryEnabled => !IsBusy && Sheet.IsEnabled(VacuumCommandTokens.Start);

    public bool ShowPause => Sheet.Shows(VacuumCommandTokens.Pause);

    public bool PauseEnabled => !IsBusy && Sheet.IsEnabled(VacuumCommandTokens.Pause);

    public bool ShowStop => Sheet.Shows(VacuumCommandTokens.Stop);

    public bool StopEnabled => !IsBusy && Sheet.IsEnabled(VacuumCommandTokens.Stop);

    public bool ShowDock => Sheet.Shows(VacuumCommandTokens.ReturnToBase);

    public bool DockEnabled => !IsBusy && Sheet.IsEnabled(VacuumCommandTokens.ReturnToBase);

    public bool ShowLocate => Sheet.Shows(VacuumCommandTokens.Locate);

    public bool LocateEnabled => !IsBusy && Sheet.IsEnabled(VacuumCommandTokens.Locate);

    public bool HasSecondary => ShowPause || ShowStop || ShowDock || ShowLocate;

    public void Update(VacuumSheet sheet)
    {
        var sameAreas = sheet.Areas.Select(area => area.Token).SequenceEqual(Sheet.Areas.Select(area => area.Token));
        var sameChoices = sheet.Choices.Select(choice => choice.Token).SequenceEqual(Sheet.Choices.Select(choice => choice.Token));
        Sheet = sheet;

        if (!sameAreas)
        {
            AreaChips = sheet.Areas.Select(area => new VacuumAreaChip(area.Token, area.Name, area.IsUnnamed)).ToArray();
            choiceIsLocal = false;
        }
        else
        {
            for (var position = 0; position < AreaChips.Count; position++)
            {
                AreaChips[position].Name = sheet.Areas[position].Name;
                AreaChips[position].IsUnnamed = sheet.Areas[position].IsUnnamed;
            }
        }

        if (sameAreas && choiceIsLocal && SelectedTokens().ToHashSet().SetEquals(sheet.ReportedAreas))
        {
            choiceIsLocal = false;
        }

        if (!choiceIsLocal)
        {
            ShowReportedAreas();
        }

        if (!sameChoices)
        {
            ChoiceChips = sheet.Choices.Select(choice => new VacuumChoiceChip(choice.Token, choice.Display)).ToArray();
        }

        for (var position = 0; position < ChoiceChips.Count; position++)
        {
            ChoiceChips[position].IsSelected = sheet.Choices[position].IsSelected;
        }

        RaiseAll();
    }

    [RelayCommand]
    private void ToggleArea(VacuumAreaChip? chip)
    {
        if (chip is null || !AreasEnabled || !AreaChips.Contains(chip))
        {
            return;
        }

        chip.IsSelected = !chip.IsSelected;
        choiceIsLocal = true;
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(SelectedText));
    }

    [RelayCommand]
    private async Task CleanAsync()
    {
        if (IsBusy || !PrimaryEnabled)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var chosen = SelectedTokens().ToArray();
            if (Sheet.AreasSelectable && (Sheet.DeviceSelection is null || !chosen.ToHashSet().SetEquals(Sheet.DeviceSelection)))
            {
                if (!await send(DeviceCommandValue.TokenSet(AreaNaming.SelectedAreasKey, chosen)))
                {
                    ShowDeviceState();
                    return;
                }
            }

            await send(DeviceCommandValue.Enum(VacuumSheet.CommandKey, VacuumCommandTokens.Start));
        }
        catch (Exception)
        {
            ShowDeviceState();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task PauseAsync() => SendVerbAsync(VacuumCommandTokens.Pause);

    [RelayCommand]
    private Task StopAsync() => SendVerbAsync(VacuumCommandTokens.Stop);

    [RelayCommand]
    private Task DockAsync() => SendVerbAsync(VacuumCommandTokens.ReturnToBase);

    [RelayCommand]
    private Task LocateAsync() => SendVerbAsync(VacuumCommandTokens.Locate);

    [RelayCommand]
    private async Task ChooseAsync(VacuumChoiceChip? choice)
    {
        if (choice is null || IsBusy || !ChoicesEnabled || choice.IsSelected || !ChoiceChips.Contains(choice))
        {
            return;
        }

        IsBusy = true;
        try
        {
            foreach (var chip in ChoiceChips)
            {
                chip.IsSelected = chip == choice;
            }

            if (!await send(DeviceCommandValue.OpenEnum(VacuumSheet.FanSpeedKey, choice.Token)))
            {
                ShowDeviceState();
            }
        }
        catch (Exception)
        {
            ShowDeviceState();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SendVerbAsync(string verb)
    {
        if (IsBusy || !Sheet.IsEnabled(verb))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await send(DeviceCommandValue.Enum(VacuumSheet.CommandKey, verb));
        }
        catch (Exception)
        {
        }
        finally
        {
            IsBusy = false;
        }
    }

    private IEnumerable<string> SelectedTokens() => AreaChips.Where(chip => chip.IsSelected).Select(chip => chip.Token);

    private void ShowReportedAreas()
    {
        foreach (var chip in AreaChips)
        {
            chip.IsSelected = Sheet.ReportedAreas.Contains(chip.Token);
        }
    }

    private void ShowDeviceState()
    {
        choiceIsLocal = false;
        ShowReportedAreas();
        for (var position = 0; position < ChoiceChips.Count; position++)
        {
            ChoiceChips[position].IsSelected = Sheet.Choices[position].IsSelected;
        }

        RaiseAll();
    }

    partial void OnIsBusyChanged(bool value) => RaiseAll();

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(Sheet));
        OnPropertyChanged(nameof(AreaChips));
        OnPropertyChanged(nameof(ChoiceChips));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(AreasHeading));
        OnPropertyChanged(nameof(SelectedText));
        OnPropertyChanged(nameof(HasAreas));
        OnPropertyChanged(nameof(AreasEnabled));
        OnPropertyChanged(nameof(HasBattery));
        OnPropertyChanged(nameof(HasCurrentArea));
        OnPropertyChanged(nameof(HasChoices));
        OnPropertyChanged(nameof(ChoicesEnabled));
        OnPropertyChanged(nameof(HasExtras));
        OnPropertyChanged(nameof(ShowPrimary));
        OnPropertyChanged(nameof(PrimaryEnabled));
        OnPropertyChanged(nameof(ShowPause));
        OnPropertyChanged(nameof(PauseEnabled));
        OnPropertyChanged(nameof(ShowStop));
        OnPropertyChanged(nameof(StopEnabled));
        OnPropertyChanged(nameof(ShowDock));
        OnPropertyChanged(nameof(DockEnabled));
        OnPropertyChanged(nameof(ShowLocate));
        OnPropertyChanged(nameof(LocateEnabled));
        OnPropertyChanged(nameof(HasSecondary));
    }
}
