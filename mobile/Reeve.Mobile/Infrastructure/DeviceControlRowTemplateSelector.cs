using Microsoft.Maui.Controls;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Infrastructure;

public sealed class DeviceControlRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? ToggleTemplate { get; set; }

    public DataTemplate? NumberTemplate { get; set; }

    public DataTemplate? EnumTemplate { get; set; }

    public DataTemplate? ChannelTemplate { get; set; }

    public DataTemplate? TextTemplate { get; set; }

    public DataTemplate? ColorTemplate { get; set; }

    public DataTemplate? ReadingTemplate { get; set; }

    public DataTemplate? PtzPadTemplate { get; set; }

    protected override DataTemplate OnSelectTemplate(object item, BindableObject container)
    {
        return item switch
        {
            CameraPtzPadRow => PtzPadTemplate!,
            ToggleControlRow => ToggleTemplate!,
            NumberControlRow => NumberTemplate!,
            EnumControlRow => EnumTemplate!,
            ChannelControlRow => ChannelTemplate!,
            TextControlRow => TextTemplate!,
            ColorControlRow => ColorTemplate!,
            _ => ReadingTemplate!,
        };
    }
}
