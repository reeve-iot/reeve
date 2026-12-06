using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class WireBytesTests
{
    private static readonly byte[] StandardBase64HoldsPlusAndSlash = [0xFB, 0xEF, 0xBE, 0xFF, 0xFE, 0x3E, 0x3F, 0x00];

    public static TheoryData<string> Records => new(WireSamples.All().Where(entry => ByteMembers(entry.Value.Value.GetType()).Any()).Select(entry => entry.Key).OrderBy(name => name));

    [Fact]
    public void The_samples_include_every_wire_record_that_has_a_byte_member()
    {
        var withBytes = typeof(Reeve.PluginHost.Protocol.Plugins.PoolPluginJson).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(Reeve.PluginHost.Protocol.Plugins.PoolPluginJson).Namespace && ByteMembers(type).Any())
            .ToHashSet();
        var sampled = WireSamples.All().Values.Select(entry => entry.Value.GetType()).ToHashSet();

        withBytes.Should().HaveCountGreaterThan(5);
        withBytes.Where(type => !sampled.Contains(type)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Records))]
    public void Bytes_of_every_record_travel_as_base64url(string name)
    {
        var (value, info) = WireSamples.All()[name];
        var type = value.GetType();
        var constructor = type.GetConstructors().OrderByDescending(candidate => candidate.GetParameters().Length).First();
        var arguments = constructor.GetParameters()
            .Select(parameter =>
            {
                var property = type.GetProperty(parameter.Name!, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase)!;
                return property.PropertyType == typeof(byte[]) ? StandardBase64HoldsPlusAndSlash : property.GetValue(value);
            })
            .ToArray();
        var carrier = constructor.Invoke(arguments);
        Convert.ToBase64String(StandardBase64HoldsPlusAndSlash).Should().ContainAll("+", "/");

        var json = JsonSerializer.Serialize(carrier, info);
        var read = JsonSerializer.Deserialize(json, info)!;

        using var document = JsonDocument.Parse(json);
        foreach (var property in ByteMembers(type))
        {
            var text = document.RootElement.GetProperty(JsonNamingPolicy.CamelCase.ConvertName(property.Name)).GetString()!;
            text.Should().NotContainAny("+", "/", "=");
            ((byte[])property.GetValue(read)!).Should().Equal(StandardBase64HoldsPlusAndSlash);
        }

        json.Should().NotContain("\\");
    }

    private static IEnumerable<System.Reflection.PropertyInfo> ByteMembers(Type type) => type
        .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
        .Where(property => property.PropertyType == typeof(byte[]) || property.PropertyType == typeof(ReadOnlyMemory<byte>));
}
