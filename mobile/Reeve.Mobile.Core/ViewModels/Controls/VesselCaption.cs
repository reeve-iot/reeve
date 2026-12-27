namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class VesselCaption
{
    public static NumberControlRow? VesselRowOf(IEnumerable<DeviceControlRow> rows) =>
        rows.OfType<NumberControlRow>().FirstOrDefault(row => row.IsControllable && row.Key != WaterHeaterBoost.DurationKey);
}
