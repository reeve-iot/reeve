using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class WorkloadObservationReplicationOptionsValidatorTests
{
    private static readonly WorkloadObservationReplicationOptionsValidator Validator = new();

    [Fact]
    public void Defaults_are_valid() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions()).Succeeded.Should().BeTrue();

    [Fact]
    public void Unset_reader_mode_with_default_intervals_resolves_to_adaptive() =>
        new WorkloadObservationReplicationOptions().EffectiveReaderMode.Should().Be(ObservationReaderMode.Adaptive);

    [Fact]
    public void A_session_queue_larger_than_its_process_queue_is_refused() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            WriterQueueBytes = 2 * WorkloadObservationReplicationOptions.MiB,
            WriterQueueProcessBytes = WorkloadObservationReplicationOptions.MiB,
        }).Failed.Should().BeTrue();

    [Fact]
    public void A_session_handover_buffer_larger_than_its_process_buffer_is_refused() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            HandoverBufferBytes = 2 * WorkloadObservationReplicationOptions.MiB,
            HandoverBufferProcessBytes = WorkloadObservationReplicationOptions.MiB,
        }).Failed.Should().BeTrue();

    [Fact]
    public void A_write_queue_smaller_than_the_handover_buffer_is_accepted() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            WriterQueueBytes = 8 * WorkloadObservationReplicationOptions.MiB,
            HandoverBufferBytes = 16 * WorkloadObservationReplicationOptions.MiB,
        }).Succeeded.Should().BeTrue();

    [Fact]
    public void A_reader_queue_larger_than_its_process_queue_is_refused() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            ReaderQueueBytes = 2 * WorkloadObservationReplicationOptions.MiB,
            ReaderQueueProcessBytes = WorkloadObservationReplicationOptions.MiB,
        }).Failed.Should().BeTrue();

    [Fact]
    public void A_non_positive_explicit_total_is_refused() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions { TotalBudgetBytes = 0 })
            .Failed.Should().BeTrue();

    [Fact]
    public void A_drain_timeout_shorter_than_the_grace_is_refused() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            HandoverGraceMilliseconds = 10_000,
            HandoverDrainTimeoutSeconds = 5,
        }).Failed.Should().BeTrue();

    [Fact]
    public void A_drain_timeout_equal_to_the_grace_is_accepted() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            HandoverGraceMilliseconds = 5000,
            HandoverDrainTimeoutSeconds = 5,
        }).Succeeded.Should().BeTrue();

    [Fact]
    public void An_oom_retry_minimum_above_its_maximum_is_refused() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            OomRetryMinSeconds = 61,
            OomRetryMaxSeconds = 60,
        }).Failed.Should().BeTrue();

    [Fact]
    public void An_oom_retry_minimum_equal_to_its_maximum_is_accepted() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            OomRetryMinSeconds = 30,
            OomRetryMaxSeconds = 30,
        }).Succeeded.Should().BeTrue();

    [Fact]
    public void Defaults_satisfy_their_ranges() =>
        Annotated(new WorkloadObservationReplicationOptions()).Should().BeTrue();

    [Fact]
    public void The_writer_pump_timings_default_to_their_documented_values()
    {
        var options = new WorkloadObservationReplicationOptions();

        options.BatchIntervalMilliseconds.Should().Be(20);
        options.MaxBatchEntries.Should().Be(256);
        options.HeartbeatIntervalMilliseconds.Should().Be(1000);
        options.OpenRetryMilliseconds.Should().Be(200);
        options.CloseFlushMilliseconds.Should().Be(1000);
        options.OomRetryMinSeconds.Should().Be(5);
        options.OomRetryMaxSeconds.Should().Be(60);
        options.InstanceRegistrationSeconds.Should().Be(60);
        options.InstanceCountCacheSeconds.Should().Be(10);
        options.HandoverGrace.Should().Be(TimeSpan.FromSeconds(5));
        options.HandoverDrainTimeout.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(nameof(WorkloadObservationReplicationOptions.BatchIntervalMilliseconds), 1L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.BatchIntervalMilliseconds), 0L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.BatchIntervalMilliseconds), 1000L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.BatchIntervalMilliseconds), 1001L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.MaxBatchEntries), 1L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.MaxBatchEntries), 0L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.MaxBatchEntries), 10_000L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.MaxBatchEntries), 10_001L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HeartbeatIntervalMilliseconds), 10L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HeartbeatIntervalMilliseconds), 9L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HeartbeatIntervalMilliseconds), 60_000L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HeartbeatIntervalMilliseconds), 60_001L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OpenRetryMilliseconds), 10L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OpenRetryMilliseconds), 9L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OpenRetryMilliseconds), 60_000L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OpenRetryMilliseconds), 60_001L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.CloseFlushMilliseconds), 0L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.CloseFlushMilliseconds), -1L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.CloseFlushMilliseconds), 60_000L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.CloseFlushMilliseconds), 60_001L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMinSeconds), 1L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMinSeconds), 0L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMinSeconds), 3600L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMinSeconds), 3601L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMaxSeconds), 1L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMaxSeconds), 0L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMaxSeconds), 3600L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.OomRetryMaxSeconds), 3601L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceRegistrationSeconds), 1L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceRegistrationSeconds), 0L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceRegistrationSeconds), 3600L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceRegistrationSeconds), 3601L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceCountCacheSeconds), 1L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceCountCacheSeconds), 0L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceCountCacheSeconds), 3600L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.InstanceCountCacheSeconds), 3601L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HandoverGraceMilliseconds), 1L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HandoverGraceMilliseconds), 0L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HandoverGraceMilliseconds), 300_000L, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.HandoverGraceMilliseconds), 300_001L, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.PerStreamBudgetBytes), 16 * WorkloadObservationReplicationOptions.GiB, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.PerStreamBudgetBytes), 16 * WorkloadObservationReplicationOptions.GiB + 1, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.TotalBudgetBytes), 16 * WorkloadObservationReplicationOptions.GiB + 1, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.RedisMaxmemoryBytes), WorkloadObservationReplicationOptions.TiB, true)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.RedisMaxmemoryBytes), WorkloadObservationReplicationOptions.TiB + 1, false)]
    [InlineData(nameof(WorkloadObservationReplicationOptions.RedisMaxmemoryBytes), -1L, false)]
    public void Each_bounded_property_accepts_its_range_and_refuses_what_lies_beyond(string property, long value, bool valid)
    {
        var info = typeof(WorkloadObservationReplicationOptions).GetProperty(property)!;
        var options = new WorkloadObservationReplicationOptions();
        info.SetValue(options, Convert.ChangeType(value, Nullable.GetUnderlyingType(info.PropertyType) ?? info.PropertyType));

        Annotated(options).Should().Be(valid);
    }

    private static bool Annotated(WorkloadObservationReplicationOptions options) =>
        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options, new System.ComponentModel.DataAnnotations.ValidationContext(options), [], validateAllProperties: true);

    [Fact]
    public void The_drain_timeout_defaults_to_the_grace_plus_five_seconds()
    {
        var options = new WorkloadObservationReplicationOptions { HandoverGraceMilliseconds = 7250 };

        options.HandoverGrace.Should().Be(TimeSpan.FromMilliseconds(7250));
        options.HandoverDrainTimeout.Should().Be(TimeSpan.FromMilliseconds(12_250));
    }

    [Fact]
    public void An_explicit_drain_timeout_is_used_as_given() =>
        new WorkloadObservationReplicationOptions { HandoverGraceMilliseconds = 250, HandoverDrainTimeoutSeconds = 30 }
            .HandoverDrainTimeout.Should().Be(TimeSpan.FromSeconds(30));

    [Fact]
    public void An_undefined_reader_mode_is_refused() =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions { ReaderMode = (ObservationReaderMode)7 })
            .Failed.Should().BeTrue();

    [Theory]
    [InlineData(ObservationReaderMode.Interrupt)]
    [InlineData(ObservationReaderMode.Adaptive)]
    public void A_full_round_interval_shorter_than_the_poll_interval_is_refused_where_it_is_used(ObservationReaderMode mode) =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            ReaderMode = mode,
            PollIntervalMilliseconds = 2_000,
            IdlePollIntervalMilliseconds = 1_000,
        }).Failed.Should().BeTrue();

    [Theory]
    [InlineData(ObservationReaderMode.Interrupt)]
    [InlineData(ObservationReaderMode.Adaptive)]
    public void A_full_round_interval_equal_to_the_poll_interval_is_accepted(ObservationReaderMode mode) =>
        Validator.Validate(null, new WorkloadObservationReplicationOptions
        {
            ReaderMode = mode,
            PollIntervalMilliseconds = 1_000,
            IdlePollIntervalMilliseconds = 1_000,
        }).Succeeded.Should().BeTrue();

    [Fact]
    public void An_unset_mode_with_a_long_poll_interval_keeps_booting_and_resolves_to_polling()
    {
        var options = new WorkloadObservationReplicationOptions
        {
            PollIntervalMilliseconds = 10_000,
            IdlePollIntervalMilliseconds = 5_000,
        };

        Validator.Validate(null, options).Succeeded.Should().BeTrue();
        options.EffectiveReaderMode.Should().Be(ObservationReaderMode.Polling);
    }

    [Fact]
    public void The_reader_mode_and_its_interval_bind_from_configuration_as_an_environment_variable_spells_them()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workloads:ObservationReplication:ReaderMode"] = "adaptive",
            ["Workloads:ObservationReplication:IdlePollIntervalMilliseconds"] = "8000",
        }).Build();

        var options = configuration.GetSection(WorkloadObservationReplicationOptions.SectionName)
            .Get<WorkloadObservationReplicationOptions>()!;

        options.ReaderMode.Should().Be(ObservationReaderMode.Adaptive);
        options.IdlePollInterval.Should().Be(TimeSpan.FromSeconds(8));
    }
}
