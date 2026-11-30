using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintMarketplaceServiceTests
{
    [Fact]
    public void BuildSourceDeepLink_GitHubRepo_WithCommitRef_ReturnsCorrectBlobUrl()
    {
        var repo = MakeRepo("https://github.com/reeve/blueprints", "main");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, "blueprints/motion-lights.json", "abc1234");

        result.Should().Be("https://github.com/reeve/blueprints/blob/abc1234/blueprints/motion-lights.json");
    }

    [Fact]
    public void BuildSourceDeepLink_GitHubRepo_NoCommitRef_UsesBranchName()
    {
        var repo = MakeRepo("https://github.com/reeve/blueprints", "develop");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, "motion.json", null);

        result.Should().Be("https://github.com/reeve/blueprints/blob/develop/motion.json");
    }

    [Fact]
    public void BuildSourceDeepLink_GitHubRepo_FileWithLeadingSlash_SlashIsStripped()
    {
        var repo = MakeRepo("https://github.com/owner/repo", "main");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, "/dir/file.json", "deadbeef");

        result.Should().Be("https://github.com/owner/repo/blob/deadbeef/dir/file.json");
    }

    [Fact]
    public void BuildSourceDeepLink_GitLabRepo_ReturnsCorrectBlobUrl()
    {
        var repo = MakeRepo("https://gitlab.com/homelab/automations", "main");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, "blueprints/alert.json", "feedcafe");

        result.Should().Be("https://gitlab.com/homelab/automations/-/blob/feedcafe/blueprints/alert.json");
    }

    [Fact]
    public void BuildSourceDeepLink_GenericGitHost_ReturnsNull()
    {
        var repo = MakeRepo("https://bitbucket.org/user/repo", "main");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, "file.json", "sha123");

        result.Should().BeNull();
    }

    [Fact]
    public void BuildSourceDeepLink_NullFile_ReturnsNull()
    {
        var repo = MakeRepo("https://github.com/owner/repo", "main");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, null, "sha123");

        result.Should().BeNull();
    }

    [Fact]
    public void BuildSourceDeepLink_EmptyFile_ReturnsNull()
    {
        var repo = MakeRepo("https://github.com/owner/repo", "main");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, "   ", "sha123");

        result.Should().BeNull();
    }

    [Fact]
    public void BuildSourceDeepLink_InvalidRepoUrl_ReturnsNull()
    {
        var repo = MakeRepo("not-a-url", "main");

        var result = BlueprintMarketplaceService.BuildSourceDeepLink(repo, "file.json", "sha123");

        result.Should().BeNull();
    }

    private static BlueprintRepository MakeRepo(string url, string branch)
        => new(
            id: Guid.NewGuid(),
            name: "Test Repo",
            url: url,
            branch: branch,
            path: "/",
            rawUrlTemplate: null,
            enabled: true,
            trustLevel: BlueprintTrustLevel.Community,
            createdByUserId: Guid.NewGuid(),
            createdUtc: DateTimeOffset.UtcNow);
}
