using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Expressions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperExpressionPreviewServiceTests : IDisposable
{
    private const string NeverOpened = "Host=localhost;Port=1;Database=never-opened;Username=none;Password=none";

    private readonly ReeveDbContext db =
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(NeverOpened).Options);

    public void Dispose() => db.Dispose();

    [Theory]
    [InlineData("jsonPath", "Collection<Int>")]
    [InlineData("jsonPathText", "Collection<String>")]
    public async Task A_path_that_multiplies_its_nodes_past_the_budget_answers_an_error_instead_of_a_value(
        string function, string term)
    {
        var result = await Preview().PreviewAsync(
            $"{function}(parseJson(\"[[[1]]]\"), \"{WildcardUnions(width: 60, depth: 3)}\", \"{term}\")",
            CancellationToken.None);

        result.Ok.Should().BeFalse();
        result.Value.Should().BeNull();
        result.Error.Should().NotBeNull();
    }

    [Fact]
    public async Task The_same_shape_of_path_within_the_budget_answers_its_nodes()
    {
        var result = await Preview().PreviewAsync(
            $"jsonPath(parseJson(\"[[1]]\"), \"{WildcardUnions(width: 60, depth: 2)}\", \"Collection<Int>\")",
            CancellationToken.None);

        result.Error.Should().BeNull();
        result.Ok.Should().BeTrue();
        result.Value.Should().BeAssignableTo<System.Collections.IList>().Which.Count.Should().Be(60 * 60);
    }

    private static string WildcardUnions(int width, int depth)
        => "$" + string.Concat(Enumerable.Repeat("[" + string.Join(",", Enumerable.Repeat("*", width)) + "]", depth));

    private HelperExpressionPreviewService Preview()
        => new(
            db,
            HelperContexts.Builder(Substitute.For<IServiceScopeFactory>(), Substitute.For<ISystemClock>(), HomeConfigs.Default),
            ExpressionDependencyWalker.Instance,
            NullLogger<HelperExpressionPreviewService>.Instance);
}
