using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class ReadContextRefusesSavesTests
{
    private static ReeveReadDbContext Context() => new(
        new DbContextOptionsBuilder<ReeveReadDbContext>().UseNpgsql("Host=localhost;Database=reeve;Username=u;Password=p").Options);

    [Fact]
    public async Task An_async_save_is_refused()
    {
        await using var context = Context();

        var save = () => context.SaveChangesAsync();

        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*never saves*");
    }

    [Fact]
    public async Task A_sync_save_is_refused()
    {
        await using var context = Context();

        var save = () => context.SaveChanges();

        save.Should().Throw<InvalidOperationException>().WithMessage("*never saves*");
    }
}
