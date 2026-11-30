using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Xunit;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class ExposureAnnotationJsonTests
{
    [Fact]
    public void An_annotation_survives_storing_and_reading()
    {
        var annotation = new ExposureAnnotation([
            new("switch.channels", 2, null, ExposureChange.Removed),
            new("outlet.channels", 1, 3, ExposureChange.ReIdentified),
            new(null, null, null, ExposureChange.Added)], true);

        ExposureAnnotationJson.Deserialize(ExposureAnnotationJson.Serialize(annotation)).Should().BeEquivalentTo(annotation);
    }

    [Fact]
    public void An_event_with_nothing_to_say_stores_nothing_and_a_missing_or_broken_value_reads_as_empty()
    {
        ExposureAnnotationJson.Serialize(ExposureAnnotation.Empty).Should().BeNull();
        ExposureAnnotationJson.Deserialize(null).Should().BeSameAs(ExposureAnnotation.Empty);
        ExposureAnnotationJson.Deserialize("{not json").Should().BeSameAs(ExposureAnnotation.Empty);
    }
}
