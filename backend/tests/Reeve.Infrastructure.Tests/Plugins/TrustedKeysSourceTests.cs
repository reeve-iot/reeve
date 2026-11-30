using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TrustedKeysSourceTests
{
    private const string KeyA = "kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uY=";
    private const string KeyB = "MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTI=";
    private const string KeyC = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    private static TrustedSigningKey Row(string key, int hour, bool revoked = false, string? note = null)
    {
        var row = new TrustedSigningKey(Guid.NewGuid(), key, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddHours(hour), note);
        if (revoked) row.Revoke(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(1));
        return row;
    }

    private static TrustedSigningKey RowWithId(Guid id, string key, int hour, string? note = null) =>
        new(id, key, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddHours(hour), note);

    private static ServiceProvider Services()
    {
        var name = "trusted-keys-" + Guid.NewGuid().ToString("N");
        return new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(name)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)))
            .BuildServiceProvider();
    }

    [Fact]
    public void Active_rows_become_trusted_oldest_first_and_revoked_rows_become_the_blocklist()
    {
        var config = TrustedKeysConfigLoader.Build([Row(KeyB, 2, note: "later"), Row(KeyA, 1), Row(KeyC, 3, revoked: true)]);

        config.Trusted.Select(t => t.PublicKeyEd25519).Should().Equal(KeyA, KeyB);
        config.Trusted[1].Note.Should().Be("later");
        config.Revoked.Should().Equal(KeyC);
    }

    [Fact]
    public void Keys_trusted_at_the_same_instant_are_ordered_by_row_id_whatever_the_fetch_order()
    {
        var low = RowWithId(Guid.Parse("00000000-0000-0000-0000-000000000001"), KeyA, 1);
        var high = RowWithId(Guid.Parse("00000000-0000-0000-0000-000000000002"), KeyB, 1);

        var oneWay = TrustedKeysConfigLoader.Build([high, low]);
        var theOther = TrustedKeysConfigLoader.Build([low, high]);

        oneWay.Trusted.Select(t => t.PublicKeyEd25519).Should().Equal(KeyA, KeyB);
        theOther.Trusted.Select(t => t.PublicKeyEd25519).Should().Equal(KeyA, KeyB);
    }

    [Fact]
    public void A_key_with_several_active_rows_is_trusted_once_with_the_oldest_rows_label()
    {
        var config = TrustedKeysConfigLoader.Build([Row(KeyA, 2, note: "newer"), Row(KeyA, 1, note: "older"), Row(KeyB, 3)]);

        config.Trusted.Select(t => t.PublicKeyEd25519).Should().Equal(KeyA, KeyB);
        config.Trusted[0].Note.Should().Be("older");
    }

    [Fact]
    public async Task Every_read_answers_from_the_table_so_a_row_written_without_a_change_entry_is_honoured_on_the_next_read()
    {
        await using var services = Services();
        var source = new DatabaseTrustedKeysSource(services.GetRequiredService<IServiceScopeFactory>());
        Guid keyId;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = Row(KeyA, 1);
            keyId = row.Id;
            db.TrustedSigningKeys.Add(row);
            await db.SaveChangesAsync();
        }

        var beforeRevoke = await source.ReadAsync();

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await db.TrustedSigningKeys.SingleAsync(k => k.Id == keyId)).Revoke(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(1));
            await db.SaveChangesAsync();
        }

        var afterRevoke = await source.ReadAsync();

        beforeRevoke.Trusted.Select(t => t.PublicKeyEd25519).Should().Equal(KeyA);
        afterRevoke.Trusted.Should().BeEmpty("a revoke an older replica wrote straight to the table is read on the next read");
        afterRevoke.Revoked.Should().Equal(KeyA);
    }
}
