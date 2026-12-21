namespace Reeve.Mobile.Core.ViewModels.Controls;

public sealed class ControlSheetRows
{
    private ControlSheetRows(
        NumberControlRow? vessel,
        DeviceControlRow? primary,
        ColorControlRow? colour,
        IReadOnlyList<DeviceControlRow> others)
    {
        Vessel = vessel;
        Primary = primary;
        Colour = colour;
        Others = others;
    }

    public NumberControlRow? Vessel { get; }

    public DeviceControlRow? Primary { get; }

    public ColorControlRow? Colour { get; }

    public IReadOnlyList<DeviceControlRow> Others { get; }

    public static ControlSheetRows From(IEnumerable<DeviceControlRow> rows, IEnumerable<DeviceControlRow>? readings = null)
    {
        var parts = rows
            .SelectMany(row => row is ChannelControlRow channel ? channel.Gangs.Cast<DeviceControlRow>() : [row])
            .Where(row => row is ToggleControlRow or NumberControlRow or EnumControlRow or TextControlRow or ColorControlRow)
            .ToArray();
        var controllable = parts.Where(row => row.IsControllable).ToArray();
        var vessel = VesselCaption.VesselRowOf(controllable);

        var power = controllable.OfType<ToggleControlRow>().Where(toggle => IsPowerKey(toggle.Key)).ToArray();
        var primary = (DeviceControlRow?)(power.Length == 1 ? power[0] : null) ?? vessel;
        var colour = controllable.OfType<ColorControlRow>().FirstOrDefault();
        var others = parts
            .Where(row => row switch
            {
                EnumControlRow or TextControlRow => true,
                NumberControlRow number => !ReferenceEquals(number, vessel),
                ToggleControlRow toggle => !ReferenceEquals(toggle, primary),
                _ => false,
            })
            .Concat((readings ?? []).OfType<ReadingControlRow>())
            .ToArray();
        return new ControlSheetRows(vessel, primary, colour, others);
    }

    public static bool IsPowerKey(string key)
        => key.EndsWith(".isOn", StringComparison.Ordinal) || key.EndsWith(".isOpen", StringComparison.Ordinal);
}

public static class NumberStepper
{
    public static double? Target(NumberControlRow row, int direction)
    {
        if (!row.IsControllable || !row.HasRange || !row.HasReport || direction == 0)
        {
            return null;
        }

        var span = row.Maximum - row.Minimum;
        var step = row.Step is double declared && declared > 0 ? declared : span / 20d;
        if (step <= 0)
        {
            return null;
        }

        var next = Math.Round(
            DialGeometry.Snap(row.Value + (Math.Sign(direction) * step), row.Minimum, row.Maximum, step),
            6,
            MidpointRounding.AwayFromZero);
        return next == row.Value ? null : next;
    }
}
