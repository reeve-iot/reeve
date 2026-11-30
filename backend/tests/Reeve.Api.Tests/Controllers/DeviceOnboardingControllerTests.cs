using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Authorization;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DeviceOnboardingControllerTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");
    private static readonly Guid InstanceA = Guid.Parse("b2b2b2b2-2222-4222-8222-222222222222");
    private static readonly Guid InstanceB = Guid.Parse("c3c3c3c3-3333-4333-8333-333333333333");
    private const string Passcode = "MT:Y.K90-SECRET-2048-CODE";

    [Fact]
    public async Task GetOffers_returns_200_with_the_service_list()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var offers = new List<DeviceOnboardingOfferDto>
        {
            new("matter", InstanceA, "Matter", new DeviceOnboardingContextDto(null)),
        };
        service.GetOffersAsync(Arg.Any<OnboardingCaller>(), Arg.Any<CancellationToken>()).Returns(offers);
        var controller = CreateController(service);

        var result = await controller.GetOffers(CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(offers);
    }

    [Fact]
    public async Task Initiate_returns_201_with_the_pending_session_when_created()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var session = PendingSession("sess-created", InstanceA);
        service.InitiateAsync(Arg.Any<OnboardingCaller>(), Arg.Any<InitiateDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(InitiateOnboardingResult.Created(session));
        var controller = CreateController(service);

        var result = await controller.Initiate(new InitiateDeviceOnboardingRequest("matter", InstanceA), CancellationToken.None);

        var obj = result.Result.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status201Created);
        obj.Value.Should().BeSameAs(session);
        session.SessionId.Should().Be("sess-created");
    }

    [Fact]
    public async Task Initiate_returns_403_when_target_is_forbidden()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.InitiateAsync(Arg.Any<OnboardingCaller>(), Arg.Any<InitiateDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(InitiateOnboardingResult.Forbidden());
        var controller = CreateController(service);

        var result = await controller.Initiate(new InitiateDeviceOnboardingRequest("matter", InstanceA), CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Initiate_returns_404_when_target_unavailable()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.InitiateAsync(Arg.Any<OnboardingCaller>(), Arg.Any<InitiateDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(InitiateOnboardingResult.TargetUnavailable());
        var controller = CreateController(service);

        var result = await controller.Initiate(new InitiateDeviceOnboardingRequest("matter", InstanceA), CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Initiate_returns_400_on_kind_mismatch()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.InitiateAsync(Arg.Any<OnboardingCaller>(), Arg.Any<InitiateDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(InitiateOnboardingResult.KindMismatch());
        var controller = CreateController(service);

        var result = await controller.Initiate(new InitiateDeviceOnboardingRequest("zwave", InstanceA), CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task GetSession_returns_200_for_the_owning_principal()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var session = PendingSession("sess-owned", InstanceA);
        service.GetSessionAsync("sess-owned", Arg.Any<OnboardingCaller>(), Arg.Any<CancellationToken>()).Returns(session);
        var controller = CreateController(service);

        var result = await controller.GetSession("sess-owned", CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(session);
    }

    [Fact]
    public async Task GetSession_returns_404_for_a_foreign_or_missing_session()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.GetSessionAsync(Arg.Any<string>(), Arg.Any<OnboardingCaller>(), Arg.Any<CancellationToken>())
            .Returns((DeviceOnboardingSessionDto?)null);
        var controller = CreateController(service);

        var result = await controller.GetSession("someone-elses-session", CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Complete_returns_200_with_the_terminal_state_on_ok()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var session = new DeviceOnboardingSessionDto(
            "sess-done", "matter", InstanceA, DeviceOnboardingSessionState.Commissioning,
            "node-42", DeviceOnboardingFailureReasonKind.None, null, null);
        service.CompleteAsync(Arg.Any<OnboardingCaller>(), Arg.Any<CompleteDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(CompleteOnboardingResult.Ok(session));
        var controller = CreateController(service);

        var result = await controller.Complete(CompleteRequest("sess-done"), CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(session);
    }

    [Fact]
    public async Task Complete_returns_404_when_service_reports_not_found()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.CompleteAsync(Arg.Any<OnboardingCaller>(), Arg.Any<CompleteDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(CompleteOnboardingResult.NotFound());
        var controller = CreateController(service);

        var result = await controller.Complete(CompleteRequest("gone"), CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Complete_returns_403_when_service_reports_forbidden()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.CompleteAsync(Arg.Any<OnboardingCaller>(), Arg.Any<CompleteDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(CompleteOnboardingResult.Forbidden());
        var controller = CreateController(service);

        var result = await controller.Complete(CompleteRequest("sess"), CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task All_endpoints_return_401_without_a_user_principal_and_never_touch_the_service()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var authz = Substitute.For<IAuthorizationService>();
        var controller = CreateController(service, authz, user: new ClaimsPrincipal(new ClaimsIdentity()));

        (await controller.GetOffers(CancellationToken.None)).Result.Should().BeOfType<UnauthorizedObjectResult>();
        (await controller.Initiate(new InitiateDeviceOnboardingRequest("matter", InstanceA), CancellationToken.None))
            .Result.Should().BeOfType<UnauthorizedObjectResult>();
        (await controller.GetSession("x", CancellationToken.None)).Result.Should().BeOfType<UnauthorizedObjectResult>();
        (await controller.Complete(CompleteRequest("x"), CancellationToken.None)).Result.Should().BeOfType<UnauthorizedObjectResult>();

        await service.DidNotReceiveWithAnyArgs().GetOffersAsync(default!, default);
        await service.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default!, default);
        await service.DidNotReceiveWithAnyArgs().GetSessionAsync(default!, default!, default);
        await service.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default!, default);
        await authz.DidNotReceiveWithAnyArgs().EnsurePermissionAsync(default, default!, default);
    }

    [Fact]
    public async Task GetOffers_returns_403_and_skips_the_service_when_the_permission_is_denied()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(UserId, PermissionCodes.DevicesOnboard, Arg.Any<CancellationToken>())
            .Returns(_ => throw new UnauthorizedAccessException("devices.onboard"));
        var controller = CreateController(service, authz);

        var result = await controller.GetOffers(CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        await service.DidNotReceiveWithAnyArgs().GetOffersAsync(default!, default);
    }

    [Fact]
    public async Task Complete_returns_403_and_skips_the_service_when_the_permission_is_denied()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(UserId, PermissionCodes.DevicesOnboard, Arg.Any<CancellationToken>())
            .Returns(_ => throw new UnauthorizedAccessException("devices.onboard"));
        var controller = CreateController(service, authz);

        var result = await controller.Complete(CompleteRequest("sess"), CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        await service.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default!, default);
    }

    [Fact]
    public async Task Initiate_checks_the_onboard_permission_then_passes_a_caller_with_the_authorized_instance_ids()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var authz = Substitute.For<IAuthorizationService>();
        service.InitiateAsync(Arg.Any<OnboardingCaller>(), Arg.Any<InitiateDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(InitiateOnboardingResult.Created(PendingSession("s", InstanceA)));
        var authorizedIds = new HashSet<Guid> { InstanceA, InstanceB };
        var controller = CreateController(service, authz, instanceIds: authorizedIds);

        await controller.Initiate(new InitiateDeviceOnboardingRequest("matter", InstanceA), CancellationToken.None);

        await authz.Received(1).EnsurePermissionAsync(UserId, PermissionCodes.DevicesOnboard, Arg.Any<CancellationToken>());
        await service.Received(1).InitiateAsync(
            Arg.Is<OnboardingCaller>(c => c.PrincipalId == UserId && c.AuthorizedInstanceIds.SetEquals(authorizedIds)),
            Arg.Any<InitiateDeviceOnboardingRequest>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetOffers_passes_a_caller_with_the_authorized_instance_ids()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.GetOffersAsync(Arg.Any<OnboardingCaller>(), Arg.Any<CancellationToken>())
            .Returns(new List<DeviceOnboardingOfferDto>());
        var authorizedIds = new HashSet<Guid> { InstanceA, InstanceB };
        var controller = CreateController(service, instanceIds: authorizedIds);

        await controller.GetOffers(CancellationToken.None);

        await service.Received(1).GetOffersAsync(
            Arg.Is<OnboardingCaller>(c => c.PrincipalId == UserId && c.AuthorizedInstanceIds.SetEquals(authorizedIds)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Complete_never_logs_the_passcode_on_success()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        service.CompleteAsync(Arg.Any<OnboardingCaller>(), Arg.Any<CompleteDeviceOnboardingRequest>(), Arg.Any<CancellationToken>())
            .Returns(CompleteOnboardingResult.Ok(PendingSession("sess", InstanceA)));
        var logs = new List<string>();
        var controller = CreateController(service, requestServices: CapturingLoggerServices(logs));

        await controller.Complete(CompleteRequest("sess"), CancellationToken.None);

        logs.Should().NotContain(line => line.Contains(Passcode, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Complete_never_logs_the_passcode_even_when_the_permission_is_denied()
    {
        var service = Substitute.For<IDeviceOnboardingService>();
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(UserId, PermissionCodes.DevicesOnboard, Arg.Any<CancellationToken>())
            .Returns(_ => throw new UnauthorizedAccessException("devices.onboard"));
        var logs = new List<string>();
        var controller = CreateController(service, authz, requestServices: CapturingLoggerServices(logs));

        var result = await controller.Complete(CompleteRequest("sess"), CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        logs.Should().NotBeEmpty("ForbiddenFromPermission logs a server-side warning");
        logs.Should().NotContain(line => line.Contains(Passcode, StringComparison.Ordinal));
    }

    private static DeviceOnboardingSessionDto PendingSession(string id, Guid instanceId) => new(
        id, "matter", instanceId, DeviceOnboardingSessionState.Pending,
        null, DeviceOnboardingFailureReasonKind.None, null, null);

    private static CompleteDeviceOnboardingRequest CompleteRequest(string sessionId) => new(
        sessionId,
        new DeviceOnboardingNetworkLocationDto("192.168.1.50", 5540),
        Passcode,
        new DeviceOnboardingDeviceDescriptorDto(0x1234, 0x5678, 0x0100));

    private static int? StatusOf<T>(ActionResult<T> result) =>
        (result.Result as ObjectResult)?.StatusCode;

    private static TestableController CreateController(
        IDeviceOnboardingService service,
        IAuthorizationService? authz = null,
        ClaimsPrincipal? user = null,
        IReadOnlySet<Guid>? instanceIds = null,
        IServiceProvider? requestServices = null)
    {
        authz ??= Substitute.For<IAuthorizationService>();
        var httpContext = new DefaultHttpContext
        {
            User = user ?? WithUser(UserId),
            RequestServices = requestServices ?? new ServiceCollection().BuildServiceProvider(),
        };

        return new TestableController(service, authz, instanceIds ?? new HashSet<Guid> { InstanceA })
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private static ClaimsPrincipal WithUser(Guid userId) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "test"));

    private static IServiceProvider CapturingLoggerServices(List<string> sink)
    {
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(new CapturingLoggerProvider(sink));
        });
        return services.BuildServiceProvider();
    }

    private sealed class TestableController(
        IDeviceOnboardingService service, IAuthorizationService authz, IReadOnlySet<Guid> instanceIds)
        : DeviceOnboardingController(service, authz, dbContext: null!)
    {
        protected override Task<IReadOnlySet<Guid>> ResolveAuthorizedInstanceIdsAsync(CancellationToken cancellationToken)
            => Task.FromResult(instanceIds);
    }

    private sealed class CapturingLoggerProvider(List<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(sink);
        public void Dispose() { }

        private sealed class CapturingLogger(List<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => sink.Add(formatter(state, exception));
        }
    }
}
