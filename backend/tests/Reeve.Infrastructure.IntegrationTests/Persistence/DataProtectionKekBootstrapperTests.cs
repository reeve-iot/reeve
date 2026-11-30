using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AwesomeAssertions;
using NSubstitute;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.KeyRing;

[Collection("InfrastructureIntegration")]
public sealed class DataProtectionKekBootstrapperTests
{
    [Fact]
    public async Task Revocation_rows_are_preserved_during_a_key_ring_bootstrap_without_a_kek()
    {
        using var db = TestDbContextFactory.Create(nameof(Revocation_rows_are_preserved_during_a_key_ring_bootstrap_without_a_kek));
        var row = new DataProtectionKey
        {
            FriendlyName = "revocation-row",
            Xml = "<revocation><revokedKey id=\"42\" /></revocation>"
        };
        db.DataProtectionKeys.Add(row);
        await db.SaveChangesAsync();
        var before = row.Xml;
        var manager = Substitute.For<IKeyManager>();
        manager.GetAllKeys().Returns([]);
        var created = Substitute.For<IKey>();
        created.KeyId.Returns(Guid.NewGuid());
        created.ExpirationDate.Returns(DateTimeOffset.UtcNow.AddDays(30));
        manager.CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(created);
        var bootstrapper = new DataProtectionKeyBootstrapper(db, manager, Options.Create(new KeyManagementOptions()),
            Substitute.For<ILogger<DataProtectionKeyBootstrapper>>(),
            new DataProtectionKekContext(ResolvedConfiguration(), Substitute.For<ISecretResolver>(), new KnownSecretRegistry()));

        await bootstrapper.EnsureActiveKeyAsync();

        (await db.DataProtectionKeys.SingleAsync(item => item.Id == row.Id)).Xml.Should().Be(before);
        manager.Received(1).CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task Existing_key_is_wrapped_atomically_and_keeps_its_key_id_on_repeated_start()
    {
        using var db = TestDbContextFactory.Create(nameof(Existing_key_is_wrapped_atomically_and_keeps_its_key_id_on_repeated_start));
        var key = new DataProtectionKey
        {
            FriendlyName = "plain-key",
            Xml = "<key id=\"stable-id\"><descriptor><masterKey requiresEncryption=\"true\"><value>plain-key-material</value></masterKey></descriptor></key>"
        };
        db.DataProtectionKeys.Add(key);
        await db.SaveChangesAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray()),
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var manager = Substitute.For<IKeyManager>();
        manager.GetAllKeys().Returns([]);
        var created = Substitute.For<IKey>();
        created.KeyId.Returns(Guid.NewGuid());
        created.ExpirationDate.Returns(DateTimeOffset.UtcNow.AddDays(30));
        manager.CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(created);
        var bootstrapper = new DataProtectionKeyBootstrapper(db, manager, Options.Create(new KeyManagementOptions()),
            Substitute.For<ILogger<DataProtectionKeyBootstrapper>>(),
            new DataProtectionKekContext(configuration, Substitute.For<ISecretResolver>(), new KnownSecretRegistry()));

        await bootstrapper.EnsureActiveKeyAsync();
        var firstXml = (await db.DataProtectionKeys.SingleAsync(row => row.Id == key.Id)).Xml;
        await bootstrapper.EnsureActiveKeyAsync();
        var secondXml = (await db.DataProtectionKeys.SingleAsync(row => row.Id == key.Id)).Xml;

        XElement.Parse(firstXml!).Attribute("id")!.Value.Should().Be("stable-id");
        firstXml.Should().Contain("stable-id");
        firstXml.Should().Contain("encryptedSecret");
        secondXml.Should().Be(firstXml);
    }

    [Fact]
    public async Task Wrapped_key_without_its_kek_refuses_bootstrap_without_changing_the_row()
    {
        using var db = TestDbContextFactory.Create(nameof(Wrapped_key_without_its_kek_refuses_bootstrap_without_changing_the_row));
        var oldKek = new DataProtectionKek("file:old", Enumerable.Repeat((byte)6, 32).ToArray());
        var plaintext = XElement.Parse("<masterKey requiresEncryption=\"true\"><value>protected-key</value></masterKey>");
        var envelope = DataProtectionKekEnvelope.Wrap(plaintext, oldKek);
        var xml = new XElement("key", new XAttribute("id", "stable-id"),
            new XElement("descriptor", new XElement("encryptedSecret",
                new XAttribute("decryptorType", typeof(DataProtectionKekXmlDecryptor).AssemblyQualifiedName!), envelope))).ToString(SaveOptions.DisableFormatting);
        var row = new DataProtectionKey { FriendlyName = "wrapped-key", Xml = xml };
        db.DataProtectionKeys.Add(row);
        await db.SaveChangesAsync();
        var before = row.Xml;
        var manager = Substitute.For<IKeyManager>();
        var bootstrapper = new DataProtectionKeyBootstrapper(db, manager, Options.Create(new KeyManagementOptions()),
            Substitute.For<ILogger<DataProtectionKeyBootstrapper>>(),
            new DataProtectionKekContext(ResolvedConfiguration(), Substitute.For<ISecretResolver>(), new KnownSecretRegistry()));

        var start = () => bootstrapper.EnsureActiveKeyAsync();

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*file KEK*");
        (await db.DataProtectionKeys.SingleAsync(key => key.Id == row.Id)).Xml.Should().Be(before);
        manager.DidNotReceive().CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public async Task Bootstrap_refuses_an_unreadable_key_before_creating_a_replacement()
    {
        using var db = TestDbContextFactory.Create(nameof(Bootstrap_refuses_an_unreadable_key_before_creating_a_replacement));
        var row = new DataProtectionKey
        {
            FriendlyName = "unreadable-key",
            Xml = $"<key id=\"{Guid.NewGuid()}\"><descriptor><masterKey requiresEncryption=\"true\"><value>key-material</value></masterKey></descriptor></key>"
        };
        db.DataProtectionKeys.Add(row);
        await db.SaveChangesAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray()),
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var manager = Substitute.For<IKeyManager>();
        manager.GetAllKeys().Returns([]);
        var created = Substitute.For<IKey>();
        created.KeyId.Returns(Guid.NewGuid());
        manager.CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(created);
        var bootstrapper = new DataProtectionKeyBootstrapper(db, manager, Options.Create(new KeyManagementOptions()),
            Substitute.For<ILogger<DataProtectionKeyBootstrapper>>(),
            new DataProtectionKekContext(configuration, Substitute.For<ISecretResolver>(), new KnownSecretRegistry()));

        var start = () => bootstrapper.EnsureActiveKeyAsync();

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not read key*");
        manager.DidNotReceive().CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>());
        (await db.DataProtectionKeys.SingleAsync(key => key.Id == row.Id)).Xml.Should().Contain("encryptedSecret");
    }

    [Fact]
    public async Task Previous_file_kek_rewraps_postgres_rows_under_the_new_version()
    {
        using var db = TestDbContextFactory.Create(nameof(Previous_file_kek_rewraps_postgres_rows_under_the_new_version));
        var oldBytes = Enumerable.Repeat((byte)3, 32).ToArray();
        var newBytes = Enumerable.Repeat((byte)4, 32).ToArray();
        var oldSource = Convert.ToBase64String(oldBytes);
        var newSource = Convert.ToBase64String(newBytes);
        var oldVersion = "file:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(oldSource)));
        var oldKek = new DataProtectionKek(oldVersion, oldBytes);
        var plaintext = XElement.Parse("<masterKey requiresEncryption=\"true\"><value>key-material</value></masterKey>");
        var protectedValue = DataProtectionKekEnvelope.Wrap(plaintext, oldKek);
        var xml = new XElement("key", new XAttribute("id", "stable-id"),
            new XElement("descriptor", new XElement("encryptedSecret",
                new XAttribute("decryptorType", typeof(DataProtectionKekXmlDecryptor).AssemblyQualifiedName!), protectedValue)))
            .ToString(SaveOptions.DisableFormatting);
        var row = new DataProtectionKey { FriendlyName = "rotating-key", Xml = xml };
        db.DataProtectionKeys.Add(row);
        await db.SaveChangesAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = newSource,
            ["DataProtection:KekPrevious"] = oldSource,
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var manager = Substitute.For<IKeyManager>();
        manager.GetAllKeys().Returns([]);
        var created = Substitute.For<IKey>();
        created.KeyId.Returns(Guid.NewGuid());
        created.ExpirationDate.Returns(DateTimeOffset.UtcNow.AddDays(30));
        manager.CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(created);
        var bootstrapper = new DataProtectionKeyBootstrapper(db, manager, Options.Create(new KeyManagementOptions()),
            Substitute.For<ILogger<DataProtectionKeyBootstrapper>>(),
            new DataProtectionKekContext(configuration, Substitute.For<ISecretResolver>(), new KnownSecretRegistry()));

        await bootstrapper.EnsureActiveKeyAsync();

        var rewritten = XElement.Parse((await db.DataProtectionKeys.SingleAsync(key => key.Id == row.Id)).Xml!);
        var encryptedSecret = rewritten.Descendants().Single(element => element.Name.LocalName == "encryptedSecret");
        var expectedVersion = "file:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(newSource)));
        DataProtectionKekEnvelope.ReadVersion(encryptedSecret).Should().Be(expectedVersion);
        DataProtectionKekEnvelope.Unwrap(encryptedSecret, version => version == expectedVersion
            ? new DataProtectionKek(expectedVersion, newBytes) : null).Should().BeEquivalentTo(plaintext);
    }

    private static IConfiguration ResolvedConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["DataProtection:SecretSettingsResolved"] = "true" }).Build();
}
