using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Reeve.Application.Telemetry;

namespace Reeve.Application.Tests;

public sealed class DomainMetricsTests : IDisposable
{
    private readonly TestMeterFactory meterFactory;
    private readonly DomainMetrics metrics;

    public DomainMetricsTests()
    {
        meterFactory = new TestMeterFactory();
        metrics = new DomainMetrics(meterFactory);
    }

    [Fact]
    public void RecordWorkflowExecutionStarted_and_Completed_do_not_throw()
    {
        var act = () =>
        {
            metrics.RecordWorkflowExecutionStarted();
            metrics.RecordWorkflowExecutionCompleted("success", 1.5);
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void RecordWorkflowExecutionCompleted_with_triggerType_does_not_throw()
    {
        var act = () =>
        {
            metrics.RecordWorkflowExecutionStarted();
            metrics.RecordWorkflowExecutionCompleted("failure", 0.5, "cron");
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void RecordWorkflowExecutionCompleted_result_can_be_timeout()
    {
        var act = () =>
        {
            metrics.RecordWorkflowExecutionStarted();
            metrics.RecordWorkflowExecutionCompleted("timeout", 30.0);
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void RecordDeviceCommand_does_not_throw()
    {
        var act = () => metrics.RecordDeviceCommand("zigbee2mqtt", "success");
        act.Should().NotThrow();
    }

    [Fact]
    public void RecordDeviceCommand_failure_does_not_throw()
    {
        var act = () => metrics.RecordDeviceCommand("virtual-devices", "failure");
        act.Should().NotThrow();
    }

    [Fact]
    public void RecordPluginError_does_not_throw()
    {
        var act = () => metrics.RecordPluginError("zigbee2mqtt");
        act.Should().NotThrow();
    }

    [Fact]
    public void RecordAuthLogin_success_does_not_throw()
    {
        var act = () => metrics.RecordAuthLogin("success");
        act.Should().NotThrow();
    }

    [Fact]
    public void RecordAuthLogin_failure_does_not_throw()
    {
        var act = () => metrics.RecordAuthLogin("failure");
        act.Should().NotThrow();
    }

    [Fact]
    public void RecordSignalRMessageSent_does_not_throw()
    {
        var act = () => metrics.RecordSignalRMessageSent();
        act.Should().NotThrow();
    }

    [Fact]
    public void Dispose_does_not_throw()
    {
        var act = () => metrics.Dispose();
        act.Should().NotThrow();
    }

    [Fact]
    public void All_metric_recording_methods_exist_and_are_callable()
    {
        var act = () =>
        {
            metrics.RecordWorkflowExecutionStarted();
            metrics.RecordWorkflowExecutionCompleted("success", 1.0);
            metrics.RecordWorkflowExecutionCompleted("failure", 0.5, "schedule");
            metrics.RecordDeviceCommand("zigbee2mqtt", "success");
            metrics.RecordDeviceCommand("virtual-devices", "failure");
            metrics.RecordPluginError("zigbee2mqtt");
            metrics.RecordAuthLogin("success");
            metrics.RecordAuthLogin("failure");
            metrics.RecordAuthLogin("locked");
            metrics.RecordSignalRMessageSent();
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void All_metric_names_are_correct_and_registered()
    {
        var recordedInstrumentNames = new List<string>();
        using var meterListener = new MeterListener();

        meterListener.InstrumentPublished += (instrument, listener) =>
        {
            if (meterFactory.Owns(instrument))
            {
                recordedInstrumentNames.Add(instrument.Name);
            }
        };

        meterListener.Start();

        metrics.RecordWorkflowExecutionStarted();
        metrics.RecordWorkflowExecutionCompleted("success", 1.0);
        metrics.RecordDeviceCommand("test-plugin", "success");
        metrics.RecordPluginError("test-plugin");
        metrics.RecordAuthLogin("success");
        metrics.RecordSignalRMessageSent();

        recordedInstrumentNames.Should().Contain(
        [
            "reeve_workflow_executions_total",
            "reeve_workflow_execution_duration_seconds",
            "reeve_device_commands_total",
            "reeve_plugin_errors_total",
            "reeve_active_workflows",
            "reeve_auth_logins_total",
            "reeve_signalr_messages_sent_total"
        ]);
    }

    [Fact]
    public void RecordClusterBusPublished_increments_cluster_bus_published_total_with_channel_tag()
    {
        long observed = 0;
        string? channelTag = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished += (instrument, l) =>
        {
            if (instrument.Name == "reeve_cluster_bus_published_total" && meterFactory.Owns(instrument))
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            observed += measurement;
            foreach (var t in tags)
                if (t.Key == "channel") channelTag = t.Value?.ToString();
        });
        listener.Start();

        metrics.RecordClusterBusPublished("plugin_enable_events");

        observed.Should().Be(1);
        channelTag.Should().Be("plugin_enable_events");
    }

    [Fact]
    public void RecordClusterBusReceived_increments_cluster_bus_received_total_with_channel_tag()
    {
        long observed = 0;
        string? channelTag = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished += (instrument, l) =>
        {
            if (instrument.Name == "reeve_cluster_bus_received_total" && meterFactory.Owns(instrument))
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            observed += measurement;
            foreach (var t in tags)
                if (t.Key == "channel") channelTag = t.Value?.ToString();
        });
        listener.Start();

        metrics.RecordClusterBusReceived("plugin_enable_events");

        observed.Should().Be(1);
        channelTag.Should().Be("plugin_enable_events");
    }

    public void Dispose() => metrics.Dispose();

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public bool Owns(Instrument instrument) => meters.Contains(instrument.Meter);

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters)
                meter.Dispose();
        }
    }
}
