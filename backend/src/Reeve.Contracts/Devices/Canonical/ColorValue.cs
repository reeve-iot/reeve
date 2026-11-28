namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Which colour representation a plugin treated as authoritative. Deliberately carries NO
/// <c>JsonStringEnumConverter</c> — unlike its string-enum siblings, it serialises as its numeric ordinal.</summary>
public enum ColorModel
{
    /// <summary>sRGB 8-bit channels were authoritative.</summary>
    Rgb = 0,

    /// <summary>Hue/Saturation were authoritative.</summary>
    HueSaturation = 1,

    /// <summary>CIE 1931 xy chromaticity was authoritative.</summary>
    Xy = 2
}

/// <summary>sRGB (<see cref="Red"/>/<see cref="Green"/>/<see cref="Blue"/>) is always populated and
/// is what every consumer should read; HS/XY are optional vendor-native extras — check <see cref="Model"/> before trusting them.</summary>
public sealed record ColorValue(
    byte Red,
    byte Green,
    byte Blue,
    ColorModel Model = ColorModel.Rgb,
    double? Hue = null,
    double? Saturation = null,
    double? X = null,
    double? Y = null,
    byte? White = null,
    byte? WarmWhite = null,
    byte? ColdWhite = null);
