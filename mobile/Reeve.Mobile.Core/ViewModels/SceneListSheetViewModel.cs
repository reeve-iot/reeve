using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Mobile.Core.Scenes;

namespace Reeve.Mobile.Core.ViewModels;

public sealed partial class SceneListSheetViewModel : ObservableObject
{
    private readonly Func<SceneChip, Task> run;

    public SceneListSheetViewModel(IReadOnlyList<SceneChip> scenes, Func<SceneChip, Task> run)
    {
        Scenes = scenes;
        this.run = run;
    }

    public static string Title => "Scenes";

    public IReadOnlyList<SceneChip> Scenes { get; }

    public Action? Closed { get; set; }

    [RelayCommand]
    private async Task RunAsync(SceneChip? chip)
    {
        if (chip is null)
        {
            return;
        }

        Closed?.Invoke();
        await run(chip);
    }
}
