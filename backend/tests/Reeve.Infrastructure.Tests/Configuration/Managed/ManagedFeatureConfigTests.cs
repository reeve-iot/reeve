using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedFeatureConfigTests : IDisposable
{
    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    [Fact]
    public async Task A_feature_whose_section_is_present_at_boot_is_managed_and_serves_the_section()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();

        await harness.ValidateAsync();

        harness.Config.IsManaged.Should().BeTrue();
        harness.Config.TryGet().Should().Be(new WidgetConfig(3));
        harness.Provider!.GetRequiredService<IManagedFeatures>().Keys.Should().Equal(ManagedHarness.Feature);
        harness.Applied.Should().Equal(new WidgetConfig(3));
    }

    [Fact]
    public void A_feature_whose_section_is_absent_at_boot_is_unmanaged_and_writable()
    {
        harness.Write("a.json", """{ "Other": { "Key": 1 } }""");
        harness.Boot();

        harness.Config.IsManaged.Should().BeFalse();
        harness.Config.Invoking(c => c.EnsureWritable()).Should().NotThrow();
        harness.Provider!.GetRequiredService<IManagedFeatures>().Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task A_managed_feature_refuses_a_write()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();

        var act = () => harness.Config.EnsureWritable();

        act.Should().Throw<FeatureManagedException>().Which.Feature.Should().Be(ManagedHarness.Feature);
    }

    [Fact]
    public async Task A_section_that_appears_after_boot_does_not_make_the_feature_managed()
    {
        harness.Write("a.json", """{ "Other": { "Key": 1 } }""");
        harness.Boot();

        harness.Write("b.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Poll();

        harness.Config.IsManaged.Should().BeFalse();
        harness.Provider!.GetRequiredService<IManagedFeatures>().Keys.Should().BeEmpty();
        await harness.ValidateAsync();
    }

    [Fact]
    public async Task An_empty_managed_section_still_counts_as_present()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": {} } }""");
        harness.Boot();

        harness.Config.IsManaged.Should().BeTrue();
        var boot = () => harness.ValidateAsync();
        await boot.Should().ThrowAsync<ManagedConfigurationException>();
    }

    [Fact]
    public async Task An_invalid_section_at_boot_refuses_the_start_and_names_the_feature()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 0 } } }""");
        harness.Boot();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Feature.Should().Be(ManagedHarness.Feature);
        thrown.Which.Section.Should().Be("Widget");
        thrown.Which.Reasons.Should().ContainSingle().Which.Should().Contain("Limit");
    }

    [Fact]
    public async Task An_invalid_change_keeps_the_last_valid_snapshot_and_reports()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": -1 } } }""");
        harness.Poll();

        harness.Config.TryGet().Should().Be(new WidgetConfig(3));
        harness.Applied.Should().Equal(new WidgetConfig(3));
        harness.Error.Should().NotBeNull();
        harness.Error!.Feature.Should().Be(ManagedHarness.Feature);
        harness.Error.Reason.Should().Contain("Limit");
    }

    [Fact]
    public async Task A_valid_change_is_applied_once_and_clears_the_error_of_an_earlier_invalid_one()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 0 } } }""");
        harness.Poll();
        harness.Error.Should().NotBeNull();

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 9 } } }""");
        harness.Poll();

        harness.Config.TryGet().Should().Be(new WidgetConfig(9));
        harness.Applied.Should().Equal(new WidgetConfig(3), new WidgetConfig(9));
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_change_the_binding_refuses_keeps_the_last_snapshot_raises_the_alert_and_clears_on_the_next_valid_change()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Refusal = config => config.Limit == 5 ? "Limit 5 is held by a running job" : null;
        harness.Boot();
        await harness.ValidateAsync();

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 5 } } }""");
        harness.Poll();

        harness.Config.TryGet().Should().Be(new WidgetConfig(3));
        harness.Applied.Should().Equal(new WidgetConfig(3));
        harness.Error.Should().NotBeNull();
        harness.Error!.Feature.Should().Be(ManagedHarness.Feature);
        harness.Error.Reason.Should().Be("Limit 5 is held by a running job");

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 6 } } }""");
        harness.Poll();

        harness.Config.TryGet().Should().Be(new WidgetConfig(6));
        harness.Applied.Should().Equal(new WidgetConfig(3), new WidgetConfig(6));
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_refused_change_is_tried_again_when_the_files_change_again_without_the_section_changing()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        var refuse = true;
        harness.Refusal = config => config.Limit == 5 && refuse ? "held" : null;
        harness.Boot();
        await harness.ValidateAsync();
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 5 } } }""");
        harness.Poll();
        harness.Error.Should().NotBeNull();

        refuse = false;
        harness.Write("b.json", """{ "Unrelated": { "Key": 1 } }""");
        harness.Poll();

        harness.Config.TryGet().Should().Be(new WidgetConfig(5));
        harness.Error.Should().BeNull();
    }

    private async Task BootAfterDeferredChangeAsync(Func<bool> busy)
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Deferral = config => config.Limit == 5 && busy() ? "another change is running" : null;
        harness.Boot();
        await harness.ValidateAsync();
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 5 } } }""");
        harness.Poll();
    }

    [Fact]
    public async Task A_change_deferred_because_the_resource_was_busy_is_applied_by_the_timer_once_it_is_free()
    {
        var busy = true;
        await BootAfterDeferredChangeAsync(() => busy);
        harness.Config.TryGet().Should().Be(new WidgetConfig(3));
        harness.Error!.Reason.Should().Contain("another change is running").And.Contain("retrying");

        busy = false;
        harness.Time.Advance(ManagedFeatureConfig<WidgetSection, WidgetConfig>.FirstRetryDelay);

        harness.Config.TryGet().Should().Be(new WidgetConfig(5));
        harness.Applied.Should().Equal(new WidgetConfig(3), new WidgetConfig(5));
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_deferred_change_keeps_retrying_with_a_growing_delay_while_the_resource_stays_busy()
    {
        var attempts = 0;
        var busy = true;
        await BootAfterDeferredChangeAsync(() =>
        {
            attempts++;
            return busy;
        });
        var first = attempts;

        harness.Time.Advance(ManagedFeatureConfig<WidgetSection, WidgetConfig>.FirstRetryDelay);
        attempts.Should().Be(first + 1);
        harness.Time.Advance(ManagedFeatureConfig<WidgetSection, WidgetConfig>.FirstRetryDelay);
        attempts.Should().Be(first + 1, "the second delay is longer than the first");
        harness.Time.Advance(ManagedFeatureConfig<WidgetSection, WidgetConfig>.FirstRetryDelay);
        attempts.Should().Be(first + 2);

        busy = false;
        harness.Time.Advance(ManagedFeatureConfig<WidgetSection, WidgetConfig>.LongestRetryDelay);

        harness.Config.TryGet().Should().Be(new WidgetConfig(5));
    }

    [Fact]
    public async Task A_deferred_change_is_dropped_when_the_file_changes_again_and_a_rule_refusal_is_not_retried()
    {
        var busy = true;
        await BootAfterDeferredChangeAsync(() => busy);
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 7 } } }""");
        harness.Poll();
        harness.Config.TryGet().Should().Be(new WidgetConfig(7));
        harness.Error.Should().BeNull();

        harness.Refusal = config => config.Limit == 8 ? "held" : null;
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 8 } } }""");
        harness.Poll();
        harness.Refusal = null;
        harness.Time.Advance(ManagedFeatureConfig<WidgetSection, WidgetConfig>.LongestRetryDelay);

        harness.Config.TryGet().Should().Be(new WidgetConfig(7));
        harness.Error!.Reason.Should().Be("held");
    }

    [Fact]
    public async Task A_change_that_fails_for_another_reason_is_invalid_until_the_files_change_and_is_not_retried()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Failure = config => config.Limit == 5 ? "broken" : null;
        harness.Boot();
        await harness.ValidateAsync();
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 5 } } }""");
        harness.Poll();
        harness.Error.Should().NotBeNull();

        harness.Failure = null;
        harness.Time.Advance(ManagedFeatureConfig<WidgetSection, WidgetConfig>.LongestRetryDelay);
        harness.Config.TryGet().Should().Be(new WidgetConfig(3));

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 5 } } }""");
        harness.Write("b.json", """{ "Unrelated": { "Key": 1 } }""");
        harness.Poll();
        harness.Config.TryGet().Should().Be(new WidgetConfig(5));
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_refusal_at_start_stops_the_boot_naming_the_feature_and_the_reason()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 5 } } }""");
        harness.Refusal = _ => "held by a running job";
        harness.Boot();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Feature.Should().Be(ManagedHarness.Feature);
        thrown.Which.Reasons.Should().Equal("held by a running job");
    }

    [Fact]
    public async Task An_unchanged_section_does_not_apply_a_second_time()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();

        harness.Write("b.json", """{ "Unrelated": { "Key": 1 } }""");
        harness.Poll();

        harness.Applied.Should().Equal(new WidgetConfig(3));
    }

    [Fact]
    public async Task A_half_written_file_keeps_the_previous_content_and_reports_one_file_level_error_that_belongs_to_no_feature()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();

        harness.Write("a.json", """{ "Managed": { "Widget": { "Lim""");
        harness.Poll();

        harness.State.Fault.Should().NotBeNull();
        harness.Config.TryGet().Should().Be(new WidgetConfig(3));
        harness.Error.Should().NotBeNull();
        harness.Error!.Feature.Should().Be(ManagedConfigurationError.FilesRule);
        harness.Error.Feature.Should().NotBe(ManagedHarness.Feature);

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 4 } } }""");
        harness.Poll();

        harness.State.Fault.Should().BeNull();
        harness.Config.TryGet().Should().Be(new WidgetConfig(4));
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_file_that_parses_again_clears_the_file_level_error_even_when_the_feature_then_reports_its_own()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();
        harness.Write("a.json", """{ "Managed": { "Widget": { "Lim""");
        harness.Poll();
        harness.Error!.Feature.Should().Be(ManagedConfigurationError.FilesRule);

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": -1 } } }""");
        harness.Poll();

        harness.Error.Should().NotBeNull();
        harness.Error!.Feature.Should().Be(ManagedHarness.Feature);
        harness.Config.TryGet().Should().Be(new WidgetConfig(3));
    }

    [Fact]
    public async Task A_broken_file_is_one_open_error_across_features_and_clears_when_it_parses_even_while_one_feature_stays_invalid()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 }, "Gadget": { "Limit": 4 } } }""");
        harness.BootTwoFeatures();
        await harness.ValidateAsync();

        harness.Write("a.json", """{ "Managed": { "Widget": { "Lim""");
        harness.Poll();

        harness.OpenErrors.Select(error => error.Feature).Should().Equal(ManagedConfigurationError.FilesRule);

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": -1 }, "Gadget": { "Limit": 4 } } }""");
        harness.Poll();

        harness.OpenErrors.Select(error => error.Feature).Should().Equal(ManagedHarness.Feature);

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 5 }, "Gadget": { "Limit": 4 } } }""");
        harness.Poll();

        harness.OpenErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_key_the_section_does_not_define_refuses_the_start_and_names_the_key()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3, "Lmit": 4 } } }""");
        harness.Boot();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Reasons.Should().ContainSingle().Which.Should().Contain("Lmit");
    }

    [Fact]
    public async Task A_key_the_section_does_not_define_in_a_later_change_keeps_the_last_valid_snapshot_and_reports_it()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();

        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 9, "Lmit": 4 } } }""");
        harness.Poll();

        harness.Config.TryGet().Should().Be(new WidgetConfig(3));
        harness.Error!.Reason.Should().Contain("Lmit");
    }

    [Fact]
    public async Task A_reload_while_a_change_is_being_read_cannot_leave_the_old_build_in_force()
    {
        var trigger = new TriggerProvider();
        ((IConfigurationBuilder)harness.Configuration).Add(new TriggerSource(trigger));
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        await harness.ValidateAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var armed = 1;
        harness.OnBind = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 0) return;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var first = Task.Run(trigger.Fire);
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 9 } } }""");
        var second = Task.Run(harness.Poll);
        SpinWait.SpinUntil(() => harness.Configuration["Managed:Widget:Limit"] == "9", TimeSpan.FromSeconds(10)).Should().BeTrue();
        release.Set();
        await Task.WhenAll(first, second);

        harness.Config.TryGet().Should().Be(new WidgetConfig(9));
    }

    [Fact]
    public async Task A_change_between_the_first_read_and_the_start_finishing_is_not_missed()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Boot();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var armed = 1;
        harness.OnBind = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 0) return;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var start = Task.Run(harness.ValidateAsync);
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 9 } } }""");
        var poll = Task.Run(harness.Poll);
        SpinWait.SpinUntil(() => harness.Configuration["Managed:Widget:Limit"] == "9", TimeSpan.FromSeconds(10)).Should().BeTrue();
        release.Set();
        await Task.WhenAll(start, poll);

        harness.Config.TryGet().Should().Be(new WidgetConfig(9));
    }

    private sealed class TriggerProvider : ConfigurationProvider
    {
        public void Fire() => OnReload();
    }

    private sealed class TriggerSource(TriggerProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }
}
