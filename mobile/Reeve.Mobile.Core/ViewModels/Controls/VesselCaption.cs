namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class VesselCaption
{
    public const string Generic = "Level";

    public static NumberControlRow? VesselRowOf(IEnumerable<DeviceControlRow> rows) =>
        rows.OfType<NumberControlRow>().FirstOrDefault(row => row.IsControllable && row.Key != WaterHeaterBoost.DurationKey);

    public static string For(IEnumerable<DeviceControlRow> rows) => Describe(VesselRowOf(rows));

    public static string Describe(NumberControlRow? vesselRow)
    {
        if (vesselRow is not { } row)
        {
            return Generic;
        }

        if (string.IsNullOrWhiteSpace(row.Unit))
        {
            return row.Label;
        }

        var suffix = Devices.CanonicalValueFormatter.Unit(row.Unit);
        return suffix.Length > 0 ? suffix : row.Label;
    }
}
