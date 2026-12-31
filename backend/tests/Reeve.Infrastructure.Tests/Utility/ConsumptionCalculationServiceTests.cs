using AwesomeAssertions;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class ConsumptionCalculationServiceTests
{
    private static DateTimeOffset T(int minutesOffset) =>
        new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutesOffset);

    private static List<SamplePoint> Samples(params (int minutes, double value)[] points) =>
        points.Select(p => new SamplePoint(T(p.minutes), p.value)).ToList();

    [Fact]
    public void CumulativeCounter_NormalDelta_ReturnsCorrectUsage()
    {
        var samples = Samples((0, 100), (60, 110), (120, 125));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().BeApproximately(25, 1e-9);
        result.NormalizedValue.Should().BeApproximately(25, 1e-9);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_ResetToLowValue_CountsNewReadingAsUseAndSetsFlag()
    {
        var samples = Samples((0, 100), (60, 20), (120, 50));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().BeApproximately(50, 1e-9);
        result.Flags.Should().Contain(UsageQualityFlag.CounterResetDetected);
        result.Flags.Should().NotContain(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_ResetToZeroAfterLargeValue_KeepsUseAfterTheReset()
    {
        var samples = Samples((0, 9990), (60, 10000), (120, 5), (180, 20));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().BeApproximately(10 + 5 + 15, 1e-9);
        result.Flags.Should().Contain(UsageQualityFlag.CounterResetDetected);
    }

    [Fact]
    public void CumulativeCounter_SmallDip_CountsNoUseBecomesBaselineAndRaisesNoFlag()
    {
        var samples = Samples((0, 100), (60, 90), (120, 100));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().BeApproximately(10, 1e-9);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_FallToExactlyHalf_IsADipNotAReset()
    {
        var samples = Samples((0, 100), (60, 50), (120, 80));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().BeApproximately(30, 1e-9);
        result.Flags.Should().NotContain(UsageQualityFlag.CounterResetDetected);
    }

    [Fact]
    public void CumulativeCounter_ZeroSamples_ReturnsMissingSamplesFlag()
    {
        var result = ConsumptionCalculator.Calculate([], MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().Be(0);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.MissingSamples);
    }

    [Fact]
    public void CumulativeCounter_OneSample_ReturnsSparseSamplesFlag()
    {
        var samples = Samples((0, 100));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().Be(0);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.SparseSamples);
    }

    [Fact]
    public void CumulativeCounter_WhUnit_NormalizesToKwh()
    {
        var samples = Samples((0, 0), (60, 2000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "Wh");

        result.RawValue.Should().BeApproximately(2000, 1e-9);
        result.NormalizedValue.Should().BeApproximately(2, 1e-9);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_CanonicalWattHourUnit_NormalizesToKwh()
    {
        var samples = Samples((0, 0), (60, 2000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "watt_hour");

        result.RawValue.Should().BeApproximately(2000, 1e-9);
        result.NormalizedValue.Should().BeApproximately(2, 1e-9);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_LiterUnit_NormalizesToM3()
    {
        var samples = Samples((0, 0), (60, 500));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "liter");

        result.RawValue.Should().BeApproximately(500, 1e-9);
        result.NormalizedValue.Should().BeApproximately(0.5, 1e-9);
        result.NormalizedUnit.Should().Be("m3");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_M3Unit_PassesThrough()
    {
        var samples = Samples((0, 10), (60, 10.5));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "m3");

        result.NormalizedValue.Should().BeApproximately(0.5, 1e-9);
        result.NormalizedUnit.Should().Be("m3");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_UnknownUnit_SetsUnsupportedConversionFlag()
    {
        var samples = Samples((0, 0), (60, 10));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "BTU");

        result.NormalizedUnit.Should().Be("BTU");
        result.Flags.Should().Contain(UsageQualityFlag.UnsupportedConversion);
        result.Flags.Should().NotContain(UsageQualityFlag.Ok);
    }

    [Fact]
    public void CumulativeCounter_ConstantReading_ReturnsZeroUsageWithOkFlag()
    {
        var samples = Samples((0, 100), (60, 100), (120, 100));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().Be(0);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void DeltaUsage_SumsAllSampleValues()
    {
        var samples = Samples((0, 1.5), (60, 2.0), (120, 0.8));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.DeltaUsage, "kWh");

        result.RawValue.Should().BeApproximately(4.3, 1e-9);
        result.NormalizedValue.Should().BeApproximately(4.3, 1e-9);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void DeltaUsage_ZeroSamples_ReturnsMissingSamplesFlag()
    {
        var result = ConsumptionCalculator.Calculate([], MeasurementKind.DeltaUsage, "kWh");

        result.RawValue.Should().Be(0);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.MissingSamples);
    }

    [Fact]
    public void DeltaUsage_OneSample_ReturnsCorrectSum()
    {
        var samples = Samples((0, 7.3));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.DeltaUsage, "kWh");

        result.RawValue.Should().BeApproximately(7.3, 1e-9);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void DeltaUsage_WhUnit_NormalizesToKwh()
    {
        var samples = Samples((0, 1500), (60, 500));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.DeltaUsage, "Wh");

        result.RawValue.Should().BeApproximately(2000, 1e-9);
        result.NormalizedValue.Should().BeApproximately(2, 1e-9);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void DeltaUsage_LitreUnit_NormalizesToM3()
    {
        var samples = Samples((0, 300), (60, 200));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.DeltaUsage, "litre");

        result.RawValue.Should().BeApproximately(500, 1e-9);
        result.NormalizedValue.Should().BeApproximately(0.5, 1e-9);
        result.NormalizedUnit.Should().Be("m3");
    }

    [Fact]
    public void DeltaUsage_UnknownUnit_SetsUnsupportedConversionFlag()
    {
        var samples = Samples((0, 10));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.DeltaUsage, "BTU");

        result.Flags.Should().Contain(UsageQualityFlag.UnsupportedConversion);
    }

    [Fact]
    public void InstantaneousPower_ConstantPower_ReturnsCorrectWh()
    {
        var samples = Samples((0, 1000), (60, 1000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "W");

        result.RawValue.Should().BeApproximately(1000, 1e-6);
        result.NormalizedValue.Should().BeApproximately(1.0, 1e-6);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void InstantaneousPower_ValueHoldsUntilTheNextReading()
    {
        var samples = Samples((0, 0), (60, 2000), (90, 0));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "W");

        result.RawValue.Should().BeApproximately(1000, 1e-6);
        result.NormalizedValue.Should().BeApproximately(1.0, 1e-6);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void InstantaneousPower_ZeroSamples_ReturnsMissingSamplesFlag()
    {
        var result = ConsumptionCalculator.Calculate([], MeasurementKind.InstantaneousPower, "W");

        result.RawValue.Should().Be(0);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.MissingSamples);
    }

    [Fact]
    public void InstantaneousPower_OneSample_IsAPartialEstimateOfZero()
    {
        var result = ConsumptionCalculator.Calculate(Samples((0, 500)), MeasurementKind.InstantaneousPower, "W");

        result.RawValue.Should().Be(0);
        result.Flags.Should().Equal(UsageQualityFlag.PartialEstimate);
    }

    [Fact]
    public void InstantaneousPower_ManyHoursWithoutAChange_AreNotAnEstimate()
    {
        var samples = Samples((0, 1000), (1, 200), (2, 1000), (182, 0));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "W");

        result.RawValue.Should().BeApproximately((1000 + 200) / 60.0 + 3000, 1e-6);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Fact]
    public void InstantaneousPower_NonWattUnit_SetsUnsupportedConversionFlag()
    {
        var samples = Samples((0, 1), (60, 1));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "kW");

        result.Flags.Should().Contain(UsageQualityFlag.UnsupportedConversion);
    }

    [Theory]
    [InlineData("W")]
    [InlineData("watt")]
    [InlineData("Watt")]
    public void InstantaneousPower_CanonicalWattUnit_IntegratesInsteadOfFlaggingUnsupported(string unit)
    {
        var samples = Samples((0, 1000), (60, 1000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, unit);

        result.RawValue.Should().BeApproximately(1000, 1e-6);
        result.NormalizedValue.Should().BeApproximately(1.0, 1e-6);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().NotContain(UsageQualityFlag.UnsupportedConversion);
    }

    [Fact]
    public void InstantaneousPower_MultipleSegments_AccumulatesCorrectly()
    {
        var samples = Samples((0, 1000), (30, 2000), (60, 0));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "W");

        var expectedWh = 1000 * 0.5 + 2000 * 0.5;
        result.RawValue.Should().BeApproximately(expectedWh, 1e-6);
        result.NormalizedValue.Should().BeApproximately(expectedWh / 1000.0, 1e-6);
        result.NormalizedUnit.Should().Be("kWh");
    }

    [Theory]
    [InlineData("wh", 1000, 1.0, "kWh", true)]
    [InlineData("Wh", 500, 0.5, "kWh", true)]
    [InlineData("kWh", 5.5, 5.5, "kWh", true)]
    [InlineData("kwh", 3.0, 3.0, "kWh", true)]
    [InlineData("liter", 1000, 1.0, "m3", true)]
    [InlineData("litre", 500, 0.5, "m3", true)]
    [InlineData("l", 250, 0.25, "m3", true)]
    [InlineData("m3", 2.5, 2.5, "m3", true)]
    [InlineData("M3", 3.0, 3.0, "m3", true)]
    [InlineData("BTU", 100, 100, "BTU", false)]
    public void NormalizeUnit_ReturnsExpectedResult(
        string unit, double raw, double expectedNorm, string expectedUnit, bool expectedSupported)
    {
        var (normalizedValue, normalizedUnit, supported) = ConsumptionCalculator.NormalizeUnit(unit, raw);

        normalizedValue.Should().BeApproximately(expectedNorm, 1e-9);
        normalizedUnit.Should().Be(expectedUnit);
        supported.Should().Be(expectedSupported);
    }

    [Fact]
    public void CumulativeCounter_ReturnsUsageOnce_NotMultipliedByBuckets()
    {
        var samples = Samples((0, 0), (60, 10), (120, 20), (180, 30));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().BeApproximately(30, 1e-9);
    }

    [Fact]
    public void DeltaUsage_ReturnsSum_NotMultipliedByBuckets()
    {
        var samples = Samples((0, 5), (60, 5), (120, 5));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.DeltaUsage, "kWh");

        result.RawValue.Should().BeApproximately(15, 1e-9);
    }

    [Fact]
    public void CumulativeCounter_UnorderedSamples_SortsBeforeCalculation()
    {
        var samples = new List<SamplePoint>
        {
            new(T(120), 130),
            new(T(0), 100),
            new(T(60), 115)
        };

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "kWh");

        result.RawValue.Should().BeApproximately(30, 1e-9);
        result.Flags.Should().ContainSingle().Which.Should().Be(UsageQualityFlag.Ok);
    }

    [Fact]
    public void InstantaneousPower_UnorderedSamples_SortsBeforeIntegration()
    {
        var samples = new List<SamplePoint>
        {
            new(T(60), 0),
            new(T(0), 1000)
        };

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "W");

        result.RawValue.Should().BeApproximately(1000, 1e-6);
    }

    [Fact]
    public void Electricity_FlatRateExample_Wh()
    {
        var samples = Samples((0, 0), (60, 420_000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "Wh");

        result.NormalizedValue.Should().BeApproximately(420, 1e-9);
        result.NormalizedUnit.Should().Be("kWh");
    }

    [Fact]
    public void Gas_CumulativeM3_PassesThrough()
    {
        var samples = Samples((0, 200), (60, 250));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "m3");

        result.NormalizedValue.Should().BeApproximately(50, 1e-9);
        result.NormalizedUnit.Should().Be("m3");
    }

    [Fact]
    public void Water_CumulativeLiters_NormalizesToM3()
    {
        var samples = Samples((0, 0), (60, 10_000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.CumulativeCounter, "liter");

        result.NormalizedValue.Should().BeApproximately(10, 1e-9);
        result.NormalizedUnit.Should().Be("m3");
    }

    [Fact]
    public void InstantaneousPower_NonWattUnit_ReturnsZeroAndSkipsIntegration()
    {
        var samples = Samples((0, 1000), (60, 1000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "kW");

        result.RawValue.Should().Be(0);
        result.NormalizedValue.Should().Be(0);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().Contain(UsageQualityFlag.UnsupportedConversion);
        result.Flags.Should().NotContain(UsageQualityFlag.Ok);
    }

    [Fact]
    public void InstantaneousPower_NonWattUnit_DoesNotSetSparseSamplesFlag()
    {
        var samples = Samples((0, 1000), (180, 1000));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, "MW");

        result.RawValue.Should().Be(0);
        result.NormalizedValue.Should().Be(0);
        result.Flags.Should().Contain(UsageQualityFlag.UnsupportedConversion);
        result.Flags.Should().NotContain(UsageQualityFlag.SparseSamples);
    }

    [Theory]
    [InlineData("kW")]
    [InlineData("MW")]
    [InlineData("BTU/h")]
    [InlineData("kWh")]
    public void InstantaneousPower_VariousNonWattUnits_ReturnZeroWithUnsupportedFlag(string unit)
    {
        var samples = Samples((0, 500), (60, 500));

        var result = ConsumptionCalculator.Calculate(samples, MeasurementKind.InstantaneousPower, unit);

        result.RawValue.Should().Be(0);
        result.NormalizedValue.Should().Be(0);
        result.Flags.Should().Contain(UsageQualityFlag.UnsupportedConversion);
    }

    [Theory]
    [InlineData(MeasurementKind.CumulativeCounter, "kWh", 0, false)]
    [InlineData(MeasurementKind.CumulativeCounter, "kWh", 1, false)]
    [InlineData(MeasurementKind.CumulativeCounter, "kWh", 2, true)]
    [InlineData(MeasurementKind.DeltaUsage, "kWh", 0, false)]
    [InlineData(MeasurementKind.DeltaUsage, "kWh", 1, true)]
    [InlineData(MeasurementKind.InstantaneousPower, "W", 0, false)]
    [InlineData(MeasurementKind.InstantaneousPower, "W", 1, false)]
    [InlineData(MeasurementKind.InstantaneousPower, "W", 2, true)]
    [InlineData(MeasurementKind.InstantaneousPower, "kWh", 2, false)]
    public void Calculate_SaysWhetherTheReadingsMeasuredAnything(MeasurementKind kind, string unit, int readings, bool measured)
    {
        var from = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var samples = Enumerable.Range(0, readings).Select(i => new SamplePoint(from.AddMinutes(i), 5)).ToList();

        var result = ConsumptionCalculator.Calculate(samples, kind, unit);

        result.Measured.Should().Be(measured);
    }
}
