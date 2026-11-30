using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Application.Tests.Devices.ModelFindings;

public sealed class DashboardDefinitionDeviceReferenceReaderTests
{
    private static readonly Guid FirstDevice = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SecondDevice = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Reads_device_tile_at_top_level()
    {
        var result = DashboardDefinitionDeviceReferenceReader.Read(Definition($"{{\"id\":\"tile\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}"));

        result.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new DashboardDeviceReference(FirstDevice, null, "root/root/tile"));
    }

    [Fact]
    public void Walks_nested_rows_and_columns()
    {
        var definition = $"{{\"version\":1,\"rootContainer\":{{\"layout\":\"rows\",\"children\":[{{\"layout\":\"columns\",\"children\":[{{\"layout\":\"leaf\",\"widgets\":[{{\"id\":\"a\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}]}}]}}]}}}}";

        DashboardDefinitionDeviceReferenceReader.Read(definition).Should().ContainSingle()
            .Which.Path.Should().Be("root/child[0]/child[0]/a");
    }

    [Fact]
    public void Reads_each_historical_chart_series_with_property_key()
    {
        var json = Definition($"{{\"id\":\"chart\",\"type\":\"historicalChart\",\"series\":[{{\"deviceId\":\"{FirstDevice}\",\"metricName\":\"sensor.temp\"}},{{\"deviceId\":\"{SecondDevice}\",\"metricName\":\"sensor.humidity\"}}]}}");

        var result = DashboardDefinitionDeviceReferenceReader.Read(json);

        result.Should().HaveCount(2);
        result.Select(r => r.PropertyKey).Should().Equal("sensor.temp", "sensor.humidity");
        result.Select(r => r.Path).Should().Equal("root/root/chart/series[0]", "root/root/chart/series[1]");
    }

    [Fact]
    public void Reads_statistics_table_series()
    {
        var result = DashboardDefinitionDeviceReferenceReader.Read(Definition($"{{\"id\":\"stats\",\"type\":\"statisticsTable\",\"series\":[{{\"deviceId\":\"{FirstDevice}\",\"metricName\":\"power\"}}]}}"));

        result.Should().ContainSingle().Which.PropertyKey.Should().Be("power");
    }

    [Fact]
    public void Reads_device_camera_entries_as_device_references()
    {
        var json = Definition($"{{\"id\":\"camera-widget\",\"type\":\"camera\",\"cameras\":[{{\"id\":\"entry\",\"source\":\"device\",\"deviceId\":\"{FirstDevice}\"}},{{\"source\":\"url\",\"deviceId\":\"{SecondDevice}\"}}]}}");

        DashboardDefinitionDeviceReferenceReader.Read(json).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new DashboardDeviceReference(FirstDevice, null, "root/root/camera-widget/entry"));
    }

    [Fact]
    public void Skips_unknown_widget_and_reads_known_sibling()
    {
        var result = DashboardDefinitionDeviceReferenceReader.Read(Definition($"{{\"id\":\"unknown\",\"type\":\"future\",\"deviceId\":\"{SecondDevice}\"}},{{\"id\":\"known\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}"));

        result.Should().ContainSingle().Which.DeviceId.Should().Be(FirstDevice);
    }

    [Fact]
    public void Malformed_json_returns_empty()
    {
        DashboardDefinitionDeviceReferenceReader.Read("{").Should().BeEmpty();
    }

    [Fact]
    public void Skips_malformed_device_id_and_reads_sibling()
    {
        var result = DashboardDefinitionDeviceReferenceReader.Read(Definition($"{{\"id\":\"bad\",\"type\":\"device\",\"deviceId\":\"nope\"}},{{\"id\":\"good\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}"));

        result.Should().ContainSingle().Which.DeviceId.Should().Be(FirstDevice);
    }

    [Fact]
    public void Skips_empty_device_id_and_reads_sibling()
    {
        var result = DashboardDefinitionDeviceReferenceReader.Read(Definition($"{{\"id\":\"empty\",\"type\":\"device\",\"deviceId\":\"{Guid.Empty}\"}},{{\"id\":\"good\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}"));

        result.Should().ContainSingle().Which.DeviceId.Should().Be(FirstDevice);
    }

    [Fact]
    public void Skips_non_object_child_container_and_reads_sibling()
    {
        var json = $"{{\"version\":1,\"rootContainer\":{{\"children\":[42,\"x\",[],{{\"widgets\":[{{\"id\":\"good\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}]}}]}}}}";

        DashboardDefinitionDeviceReferenceReader.Read(json).Should().ContainSingle()
            .Which.DeviceId.Should().Be(FirstDevice);
        DashboardDefinitionDeviceReferenceReader.Read("{\"version\":1,\"rootContainer\":[]}").Should().BeEmpty();
    }

    [Fact]
    public void Reads_widget_with_numeric_id_using_type_as_path_and_series_with_numeric_metric_name()
    {
        var json = Definition($"{{\"id\":7,\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}},{{\"id\":\"chart\",\"type\":\"historicalChart\",\"series\":[{{\"deviceId\":\"{SecondDevice}\",\"metricName\":5}}]}}");

        var result = DashboardDefinitionDeviceReferenceReader.Read(json);

        result.Should().HaveCount(2);
        result[0].Should().BeEquivalentTo(new DashboardDeviceReference(FirstDevice, null, "root/root/device"));
        result[1].Should().BeEquivalentTo(new DashboardDeviceReference(SecondDevice, null, "root/root/chart/series[0]"));
    }

    [Theory]
    [InlineData("deviceId")]
    [InlineData("type")]
    [InlineData("id")]
    public void Skips_tile_with_lone_surrogate_and_reads_sibling(string property)
    {
        var malformed = property == "deviceId"
            ? "{\"id\":\"bad\",\"type\":\"device\",\"deviceId\":\"\\uD800\"}"
            : $"{{\"id\":{(property == "id" ? "\"\\uD800\"" : "\"bad\"")},\"type\":{(property == "type" ? "\"\\uD800\"" : "\"device\"")},\"deviceId\":\"{SecondDevice}\"}}";
        var json = Definition($"{malformed},{{\"id\":\"good\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}");

        DashboardDefinitionDeviceReferenceReader.Read(json).Should().ContainSingle()
            .Which.DeviceId.Should().Be(FirstDevice);
    }

    [Fact]
    public void Skips_series_with_lone_surrogate_metric_name_and_reads_sibling()
    {
        var json = Definition($"{{\"id\":\"chart\",\"type\":\"historicalChart\",\"series\":[{{\"deviceId\":\"{SecondDevice}\",\"metricName\":\"\\uD800\"}},{{\"deviceId\":\"{FirstDevice}\",\"metricName\":\"good\"}}]}}");

        DashboardDefinitionDeviceReferenceReader.Read(json).Should().ContainSingle()
            .Which.DeviceId.Should().Be(FirstDevice);
    }

    [Fact]
    public void Malformed_sibling_property_name_does_not_throw()
    {
        var json = "{\"version\":1,\"rootContainer\":{},\"\\uD800xxxxxxxxxxx\":1}";

        DashboardDefinitionDeviceReferenceReader.Read(json).Should().BeEmpty();
    }

    [Fact]
    public void Skips_malformed_widgets_series_and_children_while_reading_valid_sibling()
    {
        var json = $"{{\"version\":1,\"rootContainer\":{{\"id\":\"root\",\"widgets\":[42,{{\"id\":\"bad\",\"type\":\"device\",\"deviceId\":42}},{{\"id\":\"chart\",\"type\":\"historicalChart\",\"series\":{{}}}},{{\"id\":\"good\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}],\"children\":[{{\"widgets\":{{}}}},{{\"widgets\":[{{\"type\":\"device\",\"deviceId\":\"{SecondDevice}\"}}]}}]}}}}";

        DashboardDefinitionDeviceReferenceReader.Read(json).Select(r => r.DeviceId)
            .Should().Equal(FirstDevice, SecondDevice);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Empty_or_null_input_returns_empty(string? json)
    {
        DashboardDefinitionDeviceReferenceReader.Read(json).Should().BeEmpty();
    }

    private static string Definition(string widgets) => $"{{\"version\":1,\"rootContainer\":{{\"id\":\"root\",\"layout\":\"leaf\",\"sizes\":[],\"children\":[],\"widgets\":[{widgets}]}}}}";

    [Fact]
    public void Helper_widgets_report_their_helper_and_device_reads_stay_unchanged()
    {
        var helper = Guid.NewGuid();
        var json = Definition($"{{\"id\":\"party\",\"type\":\"helperCounter\",\"helperId\":\"{helper}\"}},{{\"id\":\"tile\",\"type\":\"device\",\"deviceId\":\"{FirstDevice}\"}}");

        var (devices, helpers) = DashboardDefinitionDeviceReferenceReader.ReadAll(json);

        helpers.Should().ContainSingle().Which.Should().Be(new DashboardHelperReference(helper, "root/root/party"));
        devices.Should().ContainSingle().Which.DeviceId.Should().Be(FirstDevice);
        DashboardDefinitionDeviceReferenceReader.Read(json).Should().BeEquivalentTo(devices);
    }
}
