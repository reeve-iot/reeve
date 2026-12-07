using AwesomeAssertions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadCredentialPortTests
{
    private static readonly Guid InstanceId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public async Task No_material_yet_mints_and_returns_the_raw_token()
    {
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        var material = await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, existingMaterial: null);

        material.Should().Be("rwt_minted_1");
        tokens.MintCount.Should().Be(1);
        tokens.MintedFor.Should().ContainSingle().Which.Should().Be(InstanceId);
        tokens.ResolveCount.Should().Be(0, "there was nothing to resolve");
    }

    [Fact]
    public async Task A_spec_stored_under_the_gateway_token_id_replays_with_the_token_its_runtime_holds()
    {
        var tokens = new RecordingWorkloadTokenService();
        tokens.Seed("rwt_held", InstanceId);
        var port = new WorkloadCredentialPort(tokens);

        var material = await port.ResolveOrMintAsync(InstanceId, "gateway-token", "rwt_held");

        material.Should().Be("rwt_held");
        tokens.MintCount.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Absent_material_is_never_handed_to_resolve(string? existingMaterial)
    {
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, existingMaterial);

        tokens.ResolveCount.Should().Be(0);
        tokens.MintCount.Should().Be(1);
    }

    [Fact]
    public async Task Material_that_is_still_active_comes_back_unchanged_and_mints_nothing()
    {
        var tokens = new RecordingWorkloadTokenService();
        tokens.Seed("rwt_existing_active_token", InstanceId);
        var port = new WorkloadCredentialPort(tokens);

        var material = await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_existing_active_token");

        material.Should().Be("rwt_existing_active_token");
        tokens.MintCount.Should().Be(0);
        tokens.ResolveCount.Should().Be(1);
    }

    [Fact]
    public async Task A_runtime_token_bound_to_a_sibling_mints_this_instances_own()
    {
        var sibling = Guid.Parse("99999999-8888-7777-6666-555555555555");
        var tokens = new RecordingWorkloadTokenService();
        tokens.Seed("rwt_sibling_live_token", sibling);
        var port = new WorkloadCredentialPort(tokens);

        var material = await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_sibling_live_token");

        material.Should().NotBe("rwt_sibling_live_token");
        tokens.MintCount.Should().Be(1);
        tokens.MintedFor.Should().ContainSingle().Which.Should().Be(InstanceId);
        tokens.RevokeAllCount.Should().Be(0, "the sibling's token still belongs to the sibling");

        var siblingToken = await tokens.ResolveAsync("rwt_sibling_live_token");
        siblingToken.Should().NotBeNull();
        siblingToken!.InstanceId.Should().Be(sibling);
    }

    [Fact]
    public async Task This_instances_own_live_token_is_reused_beside_a_siblings()
    {
        var sibling = Guid.Parse("99999999-8888-7777-6666-555555555555");
        var tokens = new RecordingWorkloadTokenService();
        tokens.Seed("rwt_held", InstanceId);
        tokens.Seed("rwt_sibling_live_token", sibling);
        var port = new WorkloadCredentialPort(tokens);

        var material = await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_held");

        material.Should().Be("rwt_held");
        tokens.MintCount.Should().Be(0);

        var siblingToken = await tokens.ResolveAsync("rwt_sibling_live_token");
        siblingToken.Should().NotBeNull();
        siblingToken!.InstanceId.Should().Be(sibling);
    }

    [Fact]
    public async Task An_empty_instance_id_does_not_adopt_a_token_owned_by_another_instance()
    {
        var sibling = Guid.Parse("99999999-8888-7777-6666-555555555555");
        var tokens = new RecordingWorkloadTokenService();
        tokens.Seed("rwt_sibling_live_token", sibling);
        var port = new WorkloadCredentialPort(tokens);

        var material = await port.ResolveOrMintAsync(Guid.Empty, ReeveCredentials.GatewayToken, "rwt_sibling_live_token");

        material.Should().NotBe("rwt_sibling_live_token");
        tokens.MintedFor.Should().ContainSingle().Which.Should().Be(Guid.Empty);
    }

    [Fact]
    public async Task Material_that_no_longer_resolves_mints_a_fresh_one_and_revokes_nothing()
    {
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        var material = await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_revoked_token");

        material.Should().Be("rwt_minted_1");
        tokens.ResolveCount.Should().Be(1);
        tokens.MintCount.Should().Be(1);
        tokens.RevokeAllCount.Should().Be(0);
    }

    [Fact]
    public async Task Revoke_all_forwards_the_instance_and_the_audit_actor()
    {
        var actor = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        await port.RevokeAllAsync(InstanceId, actor);

        tokens.RevokeAllCount.Should().Be(1);
        tokens.RevokedFor.Should().ContainSingle().Which.Should().Be((InstanceId, (Guid?)actor));
    }

    [Fact]
    public async Task Revoke_all_is_a_system_call_so_a_switched_off_WorkloadOperations_never_blocks_the_host()
    {
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        await port.RevokeAllAsync(InstanceId);

        tokens.RevokeCallers.Should().ContainSingle().Which.Should().Be(Reeve.Application.Configuration.CapabilityCaller.System);
    }

    [Fact]
    public async Task A_revocation_fault_propagates_rather_than_being_swallowed()
    {
        var port = new WorkloadCredentialPort(new ThrowingRevokeTokenService());

        var revoke = async () => await port.RevokeAllAsync(InstanceId);

        await revoke.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("db-password")]
    [InlineData("Gateway-Token")]
    [InlineData("gateway-token ")]
    public async Task A_credential_other_than_the_gateway_token_is_refused_by_name_and_mints_nothing(string credentialId)
    {
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        var act = async () => await port.ResolveOrMintAsync(InstanceId, credentialId, existingMaterial: null);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain($"'{credentialId}'");
        tokens.MintCount.Should().Be(0);
        tokens.ResolveCount.Should().Be(0);
    }

    [Fact]
    public async Task A_dead_token_is_replaced_once_and_the_replacement_is_kept_on_every_later_apply()
    {
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        var held = await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_revoked_token");
        var replacement = held;
        for (var apply = 0; apply < 3; apply++)
        {
            held = await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, held);
        }

        held.Should().Be(replacement).And.NotBe("rwt_revoked_token");
        tokens.MintCount.Should().Be(1);
        tokens.MintedFor.Should().ContainSingle().Which.Should().Be(InstanceId);
    }

    [Fact]
    public async Task A_store_fault_while_checking_held_material_propagates_and_mints_nothing()
    {
        var tokens = new RecordingWorkloadTokenService { StoreFault = new InvalidOperationException("the database was unreachable") };
        tokens.Seed("rwt_held", InstanceId);
        var port = new WorkloadCredentialPort(tokens);

        var resolve = async () => await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_held");

        await resolve.Should().ThrowAsync<InvalidOperationException>();
        tokens.MintCount.Should().Be(0);
    }

    [Fact]
    public void A_missing_token_service_is_refused_at_construction()
    {
        var construct = () => new WorkloadCredentialPort(null!);

        construct.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task The_admin_surface_is_never_crossed()
    {
        var tokens = new RecordingWorkloadTokenService();
        var port = new WorkloadCredentialPort(tokens);

        await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_stale");
        await port.ResolveOrMintAsync(InstanceId, ReeveCredentials.GatewayToken, "rwt_minted_1");
        await port.RevokeAllAsync(InstanceId);

        tokens.MintCount.Should().Be(1);
    }

    private sealed class ThrowingRevokeTokenService : RecordingWorkloadTokenService
    {
        public override Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(
            Guid instanceId, Guid? actorUserId = null, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the database was unreachable");
    }
}
