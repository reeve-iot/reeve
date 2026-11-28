using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Devices;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace Reeve.Mobile.Controls;

public sealed class ToneText : Label
{
    public static readonly BindableProperty ToneProperty = BindableProperty.Create(
        nameof(Tone),
        typeof(TileTone),
        typeof(ToneText),
        defaultValue: TileTone.None,
        propertyChanged: (bindable, _, _) => ((ToneText)bindable).Apply());

    public TileTone Tone
    {
        get => (TileTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public ToneText() => Apply();

    private void Apply()
    {
        var role = Tone switch
        {
            TileTone.Warn => "WarnTileInk",
            TileTone.Ok => "OkTileInk",
            TileTone.Err => "ErrTileInk",
            TileTone.Info => "InfoTileInk",
            _ => "Mut",
        };
        this.SetAppThemeColor(TextColorProperty, Resolve(role + "Light"), Resolve(role + "Dark"));
    }

    private static Color Resolve(string key) =>
        MauiApplication.Current?.Resources.TryGetValue(key, out var value) == true && value is Color color
            ? color
            : Colors.Gray;
}
