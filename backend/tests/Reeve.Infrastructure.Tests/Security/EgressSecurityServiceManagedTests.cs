using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressSecurityServiceManagedTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseNpgsql("Host=db.invalid;Database=unused;Username=unused;Password=unused").Options);

    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
    private readonly IFeatureConfig<EgressAllowlistSnapshot> config = Substitute.For<IFeatureConfig<EgressAllowlistSnapshot>>();

    public void Dispose() => db.Dispose();

    public static TheoryData<string> Writes => ["add", "patch", "delete", "unblock"];

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_caller_without_egress_manage_is_refused_before_the_feature_is_asked_whether_it_is_writable(string write)
    {
        authorization.EnsurePermissionAsync(Arg.Any<Guid>(), PermissionCodes.EgressManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PermissionDeniedException(PermissionCodes.EgressManage)));
        config.When(c => c.EnsureWritable()).Throw(new FeatureManagedException(FeatureKeys.Egress));

        var act = () => Write(write);

        await act.Should().ThrowAsync<PermissionDeniedException>();
        config.DidNotReceive().EnsureWritable();
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_managed_feature_refuses_a_permitted_write(string write)
    {
        config.When(c => c.EnsureWritable()).Throw(new FeatureManagedException(FeatureKeys.Egress));

        var act = () => Write(write);

        await act.Should().ThrowAsync<FeatureManagedException>();
    }

    [Theory]
    [InlineData("Host", "bad pattern with spaces/and/path")]
    [InlineData("Host", "https://registry.example.com")]
    [InlineData("PrivateHost", "nas.lan/admin")]
    public async Task The_panel_refuses_an_invalid_host_pattern_with_a_bad_request(string kind, string pattern)
    {
        var service = new EgressSecurityService(
            db, authorization, Substitute.For<IAuditWriter>(), config,
            Substitute.For<ISystemClock>(), NullLogger<EgressSecurityService>.Instance);

        var act = () => service.AddAllowlistAsync(Guid.NewGuid(), new CreateEgressAllowlistRequest(
            [new EgressAllowlistEntryInput("Host", "ok.example.com", null), new EgressAllowlistEntryInput(kind, pattern, null)]));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private Task Write(string write)
    {
        var service = new EgressSecurityService(
            db, authorization, Substitute.For<IAuditWriter>(), config,
            Substitute.For<ISystemClock>(), NullLogger<EgressSecurityService>.Instance);
        var actor = Guid.NewGuid();
        return write switch
        {
            "add" => service.AddAllowlistAsync(actor, new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "a.example", null)])),
            "patch" => service.UpdateAllowlistEntryAsync(actor, Guid.NewGuid(), new UpdateEgressAllowlistEntryRequest(true, null)),
            "delete" => service.DeleteAllowlistEntryAsync(actor, Guid.NewGuid()),
            _ => service.UnblockAsync(actor, new UnblockEgressRequest(Guid.NewGuid())),
        };
    }
}
