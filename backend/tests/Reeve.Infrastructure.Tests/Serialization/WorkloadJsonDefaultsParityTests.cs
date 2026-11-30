using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Domain;
using Xunit;

namespace Reeve.Infrastructure.Tests.Serialization;

public sealed class WorkloadJsonDefaultsParityTests
{
    [Fact]
    public void The_library_copy_pins_the_same_settings_as_the_contracts_original()
    {
        var contracts = JsonSerializerOptionsDefaults.CanonicalWire;
        var library = WorkloadJsonDefaults.CanonicalWire;

        library.PropertyNameCaseInsensitive.Should().Be(contracts.PropertyNameCaseInsensitive);
        library.PropertyNamingPolicy.Should().BeSameAs(contracts.PropertyNamingPolicy);
        library.DefaultIgnoreCondition.Should().Be(contracts.DefaultIgnoreCondition);
        library.NumberHandling.Should().Be(contracts.NumberHandling);
        library.ReadCommentHandling.Should().Be(contracts.ReadCommentHandling);
        library.AllowTrailingCommas.Should().Be(contracts.AllowTrailingCommas);
        library.Encoder.Should().BeSameAs(contracts.Encoder);
        library.WriteIndented.Should().Be(contracts.WriteIndented);
    }

    [Fact]
    public void And_serialises_a_probe_to_the_same_bytes()
    {
        var probe = new { camelCaseName = "v", NullValue = (string?)null, Number = 1 };

        JsonSerializer.Serialize(probe, WorkloadJsonDefaults.CanonicalWire)
            .Should().Be(JsonSerializer.Serialize(probe, JsonSerializerOptionsDefaults.CanonicalWire));
    }
}
