using Microsoft.Maui.Controls.Shapes;
using Reeve.Mobile.Core.Devices;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace Reeve.Mobile.Controls;

public partial class ToneChip : ContentView
{
    public static readonly BindableProperty IconKeyProperty = BindableProperty.Create(
        nameof(IconKey),
        typeof(string),
        typeof(ToneChip),
        defaultValue: "IconUnknown",
        propertyChanged: (bindable, _, _) => ((ToneChip)bindable).ApplyGlyph());

    public static readonly BindableProperty ToneProperty = BindableProperty.Create(
        nameof(Tone),
        typeof(TileTone),
        typeof(ToneChip),
        defaultValue: TileTone.None);

    public string IconKey
    {
        get => (string)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    public TileTone Tone
    {
        get => (TileTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public ToneChip()
    {
        InitializeComponent();
        ApplyGlyph();
    }

    private static Geometry? Lookup(ResourceDictionary resources, string key) =>
        resources.TryGetValue(key, out var found) ? found as Geometry : null;

    private void ApplyGlyph()
    {
        var resources = MauiApplication.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        var geometry = Lookup(resources, IconKey) ?? Lookup(resources, "IconUnknown");
        if (geometry is not null)
        {
            Glyph.Data = geometry;
        }
    }
}
