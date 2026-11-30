using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class AdminRefreshCrashGuardTests
{
    private static ApiException Forbidden() => new((int)HttpStatusCode.Forbidden, "Forbidden");

    [Fact]
    public async Task UserManagementViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_403()
    {
        var apiClient = new FakeReeveApiClient
        {
            UsersHandler = _ => throw Forbidden(),
        };
        var sut = new UserManagementViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
        sut.Users.Should().BeEmpty();
    }

    [Fact]
    public async Task AuditViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_403()
    {
        var apiClient = new FakeReeveApiClient
        {
            AuditEntriesHandler = (_, _) => throw Forbidden(),
        };
        var sut = new AuditViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
        sut.AuditEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task AutomationsViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_403()
    {
        var apiClient = new FakeReeveApiClient
        {
            AutomationsHandler = _ => throw Forbidden(),
        };
        var sut = new AutomationsViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
        sut.Automations.Should().BeEmpty();
    }

    [Fact]
    public async Task UserManagementViewModel_RefreshAsync_does_not_crash_when_the_session_is_unauthorized()
    {
        var apiClient = new FakeReeveApiClient
        {
            UsersHandler = _ => throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated"),
        };
        var sut = new UserManagementViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task UserManagementViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_timeout()
    {
        var apiClient = new FakeReeveApiClient
        {
            UsersHandler = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        };
        var sut = new UserManagementViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task AuditViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_timeout()
    {
        var apiClient = new FakeReeveApiClient
        {
            AuditEntriesHandler = (_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        };
        var sut = new AuditViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task AutomationsViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_timeout()
    {
        var apiClient = new FakeReeveApiClient
        {
            AutomationsHandler = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        };
        var sut = new AutomationsViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task AuditViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_a_contract_drift()
    {
        var apiClient = new FakeReeveApiClient
        {
            AuditEntriesHandler = (_, _) => throw new JsonException("The JSON value could not be converted to System.Collections.Generic.IReadOnlyCollection"),
        };
        var sut = new AuditViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
        sut.AuditEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task UserManagementViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_a_contract_drift()
    {
        var apiClient = new FakeReeveApiClient
        {
            UsersHandler = _ => throw new JsonException("unexpected token"),
        };
        var sut = new UserManagementViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task AutomationsViewModel_RefreshAsync_surfaces_a_status_message_instead_of_crashing_on_a_contract_drift()
    {
        var apiClient = new FakeReeveApiClient
        {
            AutomationsHandler = _ => throw new JsonException("unexpected token"),
        };
        var sut = new AutomationsViewModel(apiClient);

        var act = () => sut.RefreshAsync();

        await act.Should().NotThrowAsync();
        sut.StatusMessage.Should().NotBeNullOrEmpty();
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task UserManagementViewModel_RefreshAsync_does_not_swallow_a_caller_initiated_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var apiClient = new FakeReeveApiClient
        {
            UsersHandler = ct =>
            {
                cts.Cancel();
                throw new OperationCanceledException(ct);
            },
        };
        var sut = new UserManagementViewModel(apiClient);

        var act = () => sut.RefreshAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        sut.IsBusy.Should().BeFalse();
    }
}
