using Android.Widget;
using Microsoft.Maui.Handlers;

namespace Reeve.Mobile.Platforms.Android;

internal sealed class LevelSliderHandler : SliderHandler
{
    private static readonly PropertyMapper<ISlider, LevelSliderHandler> LevelMapper = new(Mapper)
    {
        [nameof(ISlider.ThumbImageSource)] = static (_, _) => { },
    };

    public LevelSliderHandler()
        : base(LevelMapper)
    {
    }

    protected override SeekBar CreatePlatformView()
    {
        var bar = base.CreatePlatformView();
        var thumb = Context.GetDrawable(Resource.Drawable.level_slider_thumb);
        var inset = (thumb?.IntrinsicWidth ?? 0) / 2;

        bar.ProgressDrawable = Context.GetDrawable(Resource.Drawable.level_slider_track);
        bar.SetThumb(thumb);
        bar.ThumbOffset = inset;
        bar.SplitTrack = false;
        bar.SetPadding(inset, 0, inset, 0);
        return bar;
    }
}
