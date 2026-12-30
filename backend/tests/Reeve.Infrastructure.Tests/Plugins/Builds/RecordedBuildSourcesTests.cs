using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Plugins.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Builds;

public sealed class RecordedBuildSourcesTests : IDisposable
{
    private const string TypeId = "acme.recorded";
    private const string Version = "1.1.0";
    private const string PoolId = "pool-a";

    private static readonly byte[] Content = "the released artifact"u8.ToArray();
    private static readonly string Digest = StoredBuild.Sha256(Content);
    private static readonly string EntryDigest = new('c', 64);

    private readonly Guid repositoryId = Guid.NewGuid();
    private readonly IOciArtifactClient oci = Substitute.For<IOciArtifactClient>();
    private readonly AssetHandler assets = new();
    private readonly PluginsOptions options = new();
    private readonly ServiceProvider services;

    public RecordedBuildSourcesTests()
    {
        var database = Guid.NewGuid().ToString();
        services = new ServiceCollection().AddDbContext<ReeveDbContext>(builder => builder.UseInMemoryDatabase(database)).BuildServiceProvider();
        oci.PullBlobAsync("registry.example/acme:1.1.0", "sha256:" + Digest, Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(Content);
    }

    public void Dispose()
    {
        services.Dispose();
        assets.Dispose();
    }

    [Fact]
    public async Task The_recorded_release_of_an_oci_repository_is_pulled_by_its_digest()
    {
        await SeedAsync(PluginRepositoryProvider.Oci, "registry.example/acme:1.1.0", Digest);

        (await DownloadAsync()).Should().Equal(Content);
    }

    [Fact]
    public async Task The_recorded_release_of_a_git_repository_is_downloaded_from_its_asset()
    {
        await SeedAsync(PluginRepositoryProvider.GitHub, "https://github.com/acme/recorded/releases/download/v1.1.0/Acme.dll", Digest);

        (await DownloadAsync()).Should().Equal(Content);
    }

    [Fact]
    public async Task A_release_that_names_another_artifact_than_the_installed_one_is_refused_without_a_download()
    {
        await SeedAsync(PluginRepositoryProvider.Oci, "registry.example/acme:1.1.0", new string('d', 64));

        await FluentActions.Awaiting(DownloadAsync).Should().ThrowAsync<PluginInstallFailedException>().WithMessage("*not the installed*");
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_repository_that_is_gone_is_named_as_the_reason()
    {
        await FluentActions.Awaiting(DownloadAsync).Should().ThrowAsync<PluginInstallFailedException>().WithMessage("*not configured any more*");
    }

    [Fact]
    public async Task The_installed_build_is_the_artifact_and_the_entry_of_the_installation_record()
    {
        await InstallAsync(SignatureStatus.Unsigned, Digest);

        (await Installed().FindAsync(TypeId.ToUpperInvariant(), PoolId, CancellationToken.None)).Should().BeNull();
        (await Installed().FindAsync(TypeId, PoolId, CancellationToken.None))
            .Should().Be(new PluginBuildRef.Artifact(TypeId, Digest, repositoryId, Version, "Acme.dll", EntryDigest));
        (await Installed().FindAsync("acme.other", PoolId, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(SignatureStatus.Unsigned, false)]
    [InlineData(SignatureStatus.VerificationFailed, false)]
    [InlineData(SignatureStatus.Verified, true)]
    public async Task Where_signatures_are_required_only_a_verified_installation_is_offered(SignatureStatus status, bool offered)
    {
        options.RequireSignature = true;
        await InstallAsync(status, Digest);

        (await Installed().FindAsync(TypeId, PoolId, CancellationToken.None) is not null).Should().Be(offered);
    }

    [Fact]
    public async Task A_record_without_an_artifact_digest_names_no_build()
    {
        await InstallAsync(SignatureStatus.Unsigned, null);

        (await Installed().FindAsync(TypeId, PoolId, CancellationToken.None)).Should().BeNull();
    }

    private InstalledPluginBuilds Installed() =>
        new(services.GetRequiredService<IServiceScopeFactory>(), HostRuntimeVersion.Current, Options.Create(options));

    private async Task<byte[]> DownloadAsync()
    {
        await using var scope = services.CreateAsyncScope();
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(assets, disposeHandler: false));
        var hosts = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example", "github.com"] }));
        var release = new RecordedRelease(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            Substitute.For<IRepositoryCredentialStore>(),
            new GitHubPluginProvider(http, Options.Create(options), NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(http, hosts, Options.Create(options), NullLogger<GitLabPluginProvider>.Instance),
            oci,
            new TestPluginArtifactStore(),
            Options.Create(options));
        return await release.DownloadAsync(
            new PluginBuildRef.Artifact(TypeId, Digest, repositoryId, Version, "Acme.dll", EntryDigest), CancellationToken.None);
    }

    private async Task SeedAsync(PluginRepositoryProvider provider, string url, string sha256)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginRepositories.Add(new PluginRepository(repositoryId, "acme/recorded", "Recorded", null, true, provider, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, Version, DateTimeOffset.UnixEpoch, Manifest, url, sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }

    private async Task InstallAsync(SignatureStatus status, string? artifactSha256)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installation = new PluginInstallation(repositoryId, TypeId, Version, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(status, null);
        installation.SetArtifactSnapshot(artifactSha256, Manifest);
        db.PluginInstallations.Add(installation);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, PoolId, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }

    private static string Manifest => $$"""
    {
      "pluginTypeId": "{{TypeId}}",
      "version": "{{Version}}",
      "displayName": "Recorded",
      "dllAssetName": "Acme.dll",
      "minSdkVersion": "1.0.0",
      "sha256": "{{EntryDigest}}"
    }
    """;

    private sealed class AssetHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Content) });
    }
}
