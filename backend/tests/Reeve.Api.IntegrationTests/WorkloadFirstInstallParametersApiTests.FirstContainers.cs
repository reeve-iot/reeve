using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Testing;

namespace Reeve.Api.IntegrationTests;

public sealed partial class WorkloadFirstInstallParametersApiTests
{
    [Fact]
    public async Task An_update_that_brings_the_first_containers_stores_the_given_values_with_them()
    {
        var (repoId, instanceId) = await InstanceWithoutContainersAsync("octocat/first-containers-values");

        var update = await UpdateAsync(factory.CreateClient(), repoId, instanceId, Values((DeclaredParameter, "trace")));

        update.StatusCode.Should().Be(HttpStatusCode.Created, await update.Content.ReadAsStringAsync());
        (await ReadWorkloadRowAsync(instanceId)).GetResolvedParameters().Should().Contain(DeclaredParameter, "trace");
    }

    [Fact]
    public async Task An_update_that_brings_the_first_containers_without_values_still_creates_them()
    {
        var (repoId, instanceId) = await InstanceWithoutContainersAsync("octocat/first-containers-no-values");

        var update = await UpdateAsync(factory.CreateClient(), repoId, instanceId, null);

        update.StatusCode.Should().Be(HttpStatusCode.Created, await update.Content.ReadAsStringAsync());
        await ReadWorkloadRowAsync(instanceId);
    }

    [Fact]
    public async Task A_refused_value_refuses_the_update_that_brings_the_first_containers()
    {
        var (repoId, instanceId) = await InstanceWithoutContainersAsync("octocat/first-containers-refused");

        var update = await UpdateAsync(
            factory.CreateClient(), repoId, instanceId,
            Values((DeclaredParameter, "trace"), ($"existingClaim.{VolumeId}", "retained-adapter-data")));

        update.StatusCode.Should().Be(HttpStatusCode.BadRequest, await update.Content.ReadAsStringAsync());
        await AssertNothingOfTheNewVersionAsync(instanceId);
    }

    [Fact]
    public async Task A_failure_while_the_values_are_stored_refuses_the_update_that_brings_the_first_containers()
    {
        var (repoId, instanceId) = await InstanceWithoutContainersAsync("octocat/first-containers-failing");
        await ExecuteAsync(
            """
            CREATE OR REPLACE FUNCTION public.refuse_workload_update() RETURNS trigger LANGUAGE plpgsql
                AS $$ BEGIN RAISE EXCEPTION 'the values cannot be stored'; END $$;
            CREATE TRIGGER refuse_workload_update BEFORE UPDATE ON workloads.workload_instances
                FOR EACH ROW EXECUTE FUNCTION public.refuse_workload_update();
            """);
        try
        {
            var update = await UpdateAsync(factory.CreateClient(), repoId, instanceId, Values((DeclaredParameter, "trace")));

            update.IsSuccessStatusCode.Should().BeFalse();
        }
        finally
        {
            await ExecuteAsync(
                """
                DROP TRIGGER refuse_workload_update ON workloads.workload_instances;
                DROP FUNCTION public.refuse_workload_update();
                """);
        }

        await AssertNothingOfTheNewVersionAsync(instanceId);
    }

    [Fact]
    public async Task A_pending_provider_switch_refuses_the_update_that_brings_the_first_containers()
    {
        var (repoId, instanceId) = await InstanceWithoutContainersAsync("octocat/first-containers-held");
        var held = Substitute.For<IWorkloadProviderSwitchGate>();
        held.ReadAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadProviderSwitchPending("kubernetes", "docker", null, null, null));
        var host = Derived(services =>
        {
            services.RemoveAll<IWorkloadProviderSwitchGate>();
            services.AddSingleton(held);
        });

        var update = await UpdateAsync(host.CreateClient(), repoId, instanceId, Values((DeclaredParameter, "trace")));

        update.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, await update.Content.ReadAsStringAsync());
        await AssertNothingOfTheNewVersionAsync(instanceId);
    }

    [Fact]
    public async Task A_new_instance_shows_no_workload_row_before_the_commit_that_stores_its_values()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-containers-unseen");
        var values = Values((DeclaredParameter, "trace"));
        (await InstallAsync(repoId, values)).IsSuccessStatusCode.Should().BeTrue();
        var seenBeforeCommit = new List<int>();
        var host = Derived(services =>
        {
            services.RemoveAll<IWorkloadWriteTransaction>();
            services.AddScoped<IWorkloadWriteTransaction>(provider => new ProbedWrites(
                ActivatorUtilities.CreateInstance<WorkloadWriteTransaction>(provider),
                async () => seenBeforeCommit.Add(await CountRowsAsync())));
        });

        var create = await host.CreateInstanceAfterInstallAsync(pluginTypeId, "Unseen", values);

        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        seenBeforeCommit.Should().Equal(0);
        (await ReadWorkloadRowAsync()).GetResolvedParameters().Should().Contain(DeclaredParameter, "trace");
    }

    private static Dictionary<string, string?> Values(params (string Name, string Value)[] values)
        => values.ToDictionary(value => value.Name, value => (string?)value.Value, StringComparer.Ordinal);

    private async Task<(Guid RepositoryId, Guid InstanceId)> InstanceWithoutContainersAsync(string slug)
    {
        var repoId = await SeedRepositoryAsync(slug);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await db.PluginRepositoryReleases.Where(release => release.RepositoryId == repoId).ExecuteDeleteAsync();
        }

        await AddReleaseAsync(repoId, "1.0.0", deploys: false);
        factory.PoolsAcceptEveryBuild = true;
        var install = await InstallAsync(repoId, new Dictionary<string, string?>());
        install.IsSuccessStatusCode.Should().BeTrue(await install.Content.ReadAsStringAsync());
        var create = await CreateInstanceAsync(new Dictionary<string, string?>());
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var instanceId = (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!.Id;
        await AddReleaseAsync(repoId, "1.1.0");
        return (repoId, instanceId);
    }

    private static Task<HttpResponseMessage> UpdateAsync(
        HttpClient client, Guid repoId, Guid instanceId, IReadOnlyDictionary<string, string?>? values)
        => client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(
                "1.1.0",
                "First Install Params Instance",
                IsEnabled: false,
                GrantedPermissions: ["workloads.deploy"],
                AcknowledgedAnomalies: ["unsigned_install"],
                WorkloadConsentAcknowledged: true,
                DeploymentParameters: values,
                InstanceId: instanceId));

    private async Task AssertNothingOfTheNewVersionAsync(Guid instanceId)
    {
        (await InstalledVersionAsync()).Should().Be("1.0.0");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Workloads().WorkloadInstances.CountAsync(row => row.GroupInstanceId == instanceId)).Should().Be(0);
    }

    private async Task<string?> InstalledVersionAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return (await db.PluginInstallations.AsNoTracking().SingleAsync(row => row.PluginTypeId == pluginTypeId))
            .InstalledVersion;
    }

    private async Task<int> CountRowsAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.Workloads().WorkloadInstances.CountAsync(row => row.GroupId == pluginTypeId);
    }

    private async Task ExecuteAsync(string sql)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private WebApplicationFactory<Program> Derived(Action<IServiceCollection> configure)
    {
        var derived = factory.WithWebHostBuilder(builder => builder.ConfigureServices(configure));
        derivedFactories.Add(derived);
        return derived;
    }

    private sealed class ProbedWrites(IWorkloadWriteTransaction inner, Func<Task> beforeTheCommit) : IWorkloadWriteTransaction
    {
        public Task<T> RunAsync<T>(Func<Task<T>> write, Func<T, bool> keeps, CancellationToken cancellationToken)
            => inner.RunAsync(
                async () =>
                {
                    var result = await write();
                    await beforeTheCommit();
                    return result;
                },
                keeps,
                cancellationToken);
    }
}
