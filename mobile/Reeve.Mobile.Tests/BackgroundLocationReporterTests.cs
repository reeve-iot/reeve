using Microsoft.Extensions.Time.Testing;
using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class BackgroundLocationReporterTests
{
    private const int SignedIn = 0;

    [Fact]
    public async Task After_a_gap_the_newest_fix_is_sent_before_the_backlog()
    {
        var away = new LocationInfo(52.2297, 21.0122, 100, 5, null, null);
        var stillAway = new LocationInfo(52.2300, 21.0130, 100, 5, null, null);
        var home = new LocationInfo(50.0647, 19.9450, 200, 10, null, null);
        var delivered = new List<Reeve.Contracts.UpdateUserLocationRequest>();
        var online = false;

        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                if (!online)
                {
                    throw new InvalidOperationException("offline");
                }

                delivered.Add(request);
                return Task.CompletedTask;
            }
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));

        await Swallow(() => sut.ReportAsync(away, SignedIn, CancellationToken.None));
        await Swallow(() => sut.ReportAsync(stillAway, SignedIn, CancellationToken.None));
        sut.PendingReportCount.Should().Be(2);

        online = true;
        await sut.ReportAsync(home, SignedIn, CancellationToken.None);

        sut.PendingReportCount.Should().Be(0);
        delivered.Select(request => request.Latitude).Should().HaveCount(3)
            .And.StartWith(home.Latitude, "the fix that says where the phone is now goes first, so the server's latest fix never moves backwards")
            .And.Contain([away.Latitude, stillAway.Latitude], "the backlog still reaches the server as history");
    }

    [Fact]
    public async Task Every_send_says_how_long_ago_its_fix_was_captured()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-20T18:10:00Z"));
        var delivered = new List<Reeve.Contracts.UpdateUserLocationRequest>();
        var online = false;
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                if (!online)
                {
                    throw new InvalidOperationException("offline");
                }

                delivered.Add(request);
                return Task.CompletedTask;
            }
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"),
            clock);

        await Swallow(() => sut.ReportAsync(new LocationInfo(52.0, 21.0), SignedIn, CancellationToken.None));
        clock.Advance(TimeSpan.FromMinutes(4));
        online = true;
        await sut.ReportAsync(new LocationInfo(50.0, 19.0), SignedIn, CancellationToken.None);

        delivered.Should().HaveCount(2);
        delivered.Select(request => request.SentAtUtc - request.RecordedAtUtc).Should().Equal(
            [TimeSpan.Zero, TimeSpan.FromMinutes(4)],
            "the server derives each capture time from this age, so a phone clock that is off cannot reorder the fixes");
    }

    [Fact]
    public async Task ReportAsync_leaves_no_pending_reports_when_the_send_succeeds()
    {
        var apiClient = new FakeReeveApiClient();
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));

        await sut.ReportAsync(new LocationInfo(52.2297, 21.0122), SignedIn, CancellationToken.None);

        sut.PendingReportCount.Should().Be(0);
    }

    [Fact]
    public async Task ReportAsync_does_not_grow_the_pending_queue_without_bound_when_sends_keep_failing()
    {
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (_, _) => throw new InvalidOperationException("offline"),
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));

        for (var i = 0; i < 500; i++)
        {
            var act = () => sut.ReportAsync(new LocationInfo(52.2297, 21.0122), SignedIn, CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        sut.PendingReportCount.Should().BeLessThanOrEqualTo(100);
    }

    [Fact]
    public async Task ReportAsync_does_not_let_a_permanently_poisoned_head_block_newer_reports_forever()
    {
        var delivered = new List<double>();
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                if (request.Latitude == 1.0)
                {
                    throw new InvalidOperationException("poison");
                }

                delivered.Add(request.Latitude!.Value);
                return Task.CompletedTask;
            },
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));

        await Swallow(() => sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None));
        for (var i = 0; i < 10; i++)
        {
            await Swallow(() => sut.ReportAsync(new LocationInfo(2.0, 2.0), SignedIn, CancellationToken.None));
        }

        delivered.Should().Contain(2.0, "the poison head must not wedge the queue against newer fixes");
        sut.PendingReportCount.Should().Be(0);
    }

    [Fact]
    public async Task Stamps_the_installation_id_and_handset_name_on_every_report()
    {
        Reeve.Contracts.UpdateUserLocationRequest? sent = null;
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                sent = request;
                return Task.CompletedTask;
            },
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-a"),
            new StubDeviceNameProvider("Pixel 8"));

        await sut.ReportAsync(new LocationInfo(54.0, 18.0), SignedIn, CancellationToken.None);

        sent.Should().NotBeNull();
        sent!.ReporterLabel.Should().Be("install-a");
        sent.DeviceName.Should().Be("Pixel 8");
    }

    [Fact]
    public async Task Reports_without_a_label_when_no_installation_id_could_be_persisted()
    {
        Reeve.Contracts.UpdateUserLocationRequest? sent = null;
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                sent = request;
                return Task.CompletedTask;
            },
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider(null),
            new StubDeviceNameProvider("Pixel 8"));

        await sut.ReportAsync(new LocationInfo(54.0, 18.0), SignedIn, CancellationToken.None);

        sent!.ReporterLabel.Should().BeNull("an unlabelled report is the pre-split behaviour, not a fresh device");
    }

    [Fact]
    public async Task ClearPending_drops_the_queued_fixes_so_a_later_session_never_sends_them()
    {
        var failing = true;
        var sent = new List<double>();
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                if (failing)
                {
                    throw new InvalidOperationException("offline");
                }

                sent.Add(request.Latitude!.Value);
                return Task.CompletedTask;
            },
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));
        await Swallow(() => sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None));
        await Swallow(() => sut.ReportAsync(new LocationInfo(2.0, 2.0), SignedIn, CancellationToken.None));

        sut.ClearPending();
        failing = false;
        await sut.ReportAsync(new LocationInfo(3.0, 3.0), SignedIn, CancellationToken.None);

        sut.PendingReportCount.Should().Be(0);
        sent.Should().Equal([3.0], "the cleared fixes belonged to the previous session");
    }

    [Fact]
    public async Task A_changed_server_address_drops_the_fixes_queued_for_the_old_server()
    {
        var failing = true;
        var sent = new List<double>();
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                if (failing)
                {
                    throw new InvalidOperationException("offline");
                }

                sent.Add(request.Latitude!.Value);
                return Task.CompletedTask;
            },
        };
        var session = new FakeSessionManager { BaseUrl = "https://old.example.com" };
        var sut = new BackgroundLocationReporter(
            apiClient,
            session,
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));
        await Swallow(() => sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None));

        session.BaseUrl = "https://new.example.com";
        failing = false;
        await sut.ReportAsync(new LocationInfo(2.0, 2.0), SignedIn, CancellationToken.None);

        sent.Should().Equal([2.0], "a fix queued for one server must never reach another");
    }

    [Fact]
    public async Task A_clear_while_a_send_is_in_flight_does_not_fault_the_flush()
    {
        BackgroundLocationReporter? sut = null;
        var sent = new List<double>();
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                sent.Add(request.Latitude!.Value);
                if (request.Latitude == 1.0)
                {
                    sut!.ClearPending();
                }

                return Task.CompletedTask;
            },
        };
        sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));

        await sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None);
        await sut.ReportAsync(new LocationInfo(2.0, 2.0), SignedIn, CancellationToken.None);

        sut.PendingReportCount.Should().Be(0);
        sent.Should().Equal([1.0, 2.0], "the clear emptied the queue under the in-flight send, and a later fix still goes out");
    }

    [Fact]
    public async Task A_fix_captured_before_a_sign_out_is_not_sent_under_the_next_account()
    {
        var sent = new List<double>();
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                sent.Add(request.Latitude!.Value);
                return Task.CompletedTask;
            },
        };
        var session = new FakeSessionManager { SessionEpoch = 1 };
        var sut = new BackgroundLocationReporter(
            apiClient,
            session,
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));
        var capturedUnderFirstAccount = session.SessionEpoch;

        session.IsAuthenticated = false;
        session.SessionEpoch = 2;
        sut.ClearPending();
        await sut.ReportAsync(new LocationInfo(1.0, 1.0), capturedUnderFirstAccount, CancellationToken.None);

        sut.PendingReportCount.Should().Be(0, "the fix belongs to the signed-out account");

        session.IsAuthenticated = true;
        session.SessionEpoch = 3;
        await sut.ReportAsync(new LocationInfo(2.0, 2.0), session.SessionEpoch, CancellationToken.None);

        sent.Should().Equal([2.0], "only the fix taken under the new account may reach it");
    }

    [Fact]
    public async Task A_fix_queued_in_one_session_is_not_sent_in_the_next_even_before_the_clear_lands()
    {
        var failing = true;
        var sent = new List<double>();
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (request, _) =>
            {
                if (failing)
                {
                    throw new InvalidOperationException("offline");
                }

                sent.Add(request.Latitude!.Value);
                return Task.CompletedTask;
            },
        };
        var session = new FakeSessionManager { SessionEpoch = 1 };
        var sut = new BackgroundLocationReporter(
            apiClient,
            session,
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));
        await Swallow(() => sut.ReportAsync(new LocationInfo(1.0, 1.0), session.SessionEpoch, CancellationToken.None));

        session.SessionEpoch = 3;
        failing = false;
        await sut.ReportAsync(new LocationInfo(2.0, 2.0), session.SessionEpoch, CancellationToken.None);

        sut.PendingReportCount.Should().Be(0);
        sent.Should().Equal([2.0], "the queued fix was taken under the previous session");
    }

    private const string LimitDetail =
        "This account already has 10 location reporters. Delete a presence device it no longer uses before reporting from another one.";

    [Fact]
    public async Task A_refused_reporter_says_why_and_holds_off_sending_until_the_hold_off_has_passed()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-21T08:00:00Z"));
        var refusing = true;
        var sends = 0;
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (_, _) =>
            {
                sends++;
                if (refusing)
                {
                    throw new ApiException(409, LimitDetail, Reeve.Contracts.LocationErrorCodes.ReporterLimitReached);
                }

                return Task.CompletedTask;
            },
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"),
            clock);

        await sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None);

        sends.Should().Be(1);
        sut.Refusal.Should().Contain(LimitDetail, "the user has to learn which device to delete");
        sut.PendingReportCount.Should().Be(0, "the server will refuse every queued fix the same way");

        clock.Advance(BackgroundLocationReporter.RefusalHoldOff - TimeSpan.FromSeconds(1));
        await sut.ReportAsync(new LocationInfo(2.0, 2.0), SignedIn, CancellationToken.None);
        sends.Should().Be(1, "a refused phone must not send every fix it takes");

        refusing = false;
        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.ReportAsync(new LocationInfo(3.0, 3.0), SignedIn, CancellationToken.None);

        sends.Should().Be(2, "once the hold-off has passed the phone asks again, since a device may have been deleted");
        sut.Refusal.Should().BeNull("the server took the fix");
    }

    [Fact]
    public async Task Clearing_the_queue_forgets_a_refusal_so_the_next_account_or_server_is_asked()
    {
        var sends = 0;
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (_, _) =>
            {
                sends++;
                throw new ApiException(409, LimitDetail, Reeve.Contracts.LocationErrorCodes.ReporterLimitReached);
            },
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));
        await sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None);

        sut.ClearPending();

        sut.Refusal.Should().BeNull();
        await sut.ReportAsync(new LocationInfo(2.0, 2.0), SignedIn, CancellationToken.None);
        sends.Should().Be(2);
    }

    [Fact]
    public async Task A_failure_other_than_a_refusal_is_not_shown_as_one()
    {
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (_, _) => throw new ApiException(503, "Service Unavailable"),
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"));

        var report = () => sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None);

        await report.Should().ThrowAsync<ApiException>();
        sut.Refusal.Should().BeNull();
        sut.PendingReportCount.Should().Be(1, "an outage is retried with the queue as before");
    }

    [Fact]
    public async Task A_conflict_without_the_limit_code_is_retried_like_an_outage_and_not_shown_as_a_refusal()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-21T08:00:00Z"));
        var racing = true;
        var sends = 0;
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (_, _) =>
            {
                sends++;
                if (racing)
                {
                    throw new ApiException(409, "The resource was modified by another request. Reload and try again.");
                }

                return Task.CompletedTask;
            },
        };
        var sut = new BackgroundLocationReporter(
            apiClient,
            new FakeSessionManager(),
            new StubInstallationIdProvider("install-test"),
            new StubDeviceNameProvider("Test phone"),
            clock);

        var report = () => sut.ReportAsync(new LocationInfo(1.0, 1.0), SignedIn, CancellationToken.None);

        await report.Should().ThrowAsync<ApiException>();
        sut.Refusal.Should().BeNull("a lost race is not the reporter limit");
        sut.PendingReportCount.Should().Be(1, "the fix stays queued for the next send");

        racing = false;
        await sut.ReportAsync(new LocationInfo(2.0, 2.0), SignedIn, CancellationToken.None);

        sends.Should().Be(3, "the next fix is sent at once, with no hold-off, and the queued one follows it");
        sut.PendingReportCount.Should().Be(0);
    }

    private static async Task Swallow(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private sealed class StubInstallationIdProvider(string? id) : IInstallationIdProvider
    {
        public Task<string?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(id);
    }

    private sealed class StubDeviceNameProvider(string name) : IDeviceNameProvider
    {
        public string DeviceName => name;
    }
}
