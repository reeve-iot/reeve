using System.Security.Cryptography;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class DataProtectionKekEnvelopeTests
{
    [Fact]
    public void Oldest_referenced_version_ignores_plaintext_rows_and_orders_provider_versions_numerically()
    {
        static string Wrapped(string version) => DataProtectionKekEnvelope.Wrap(
            XElement.Parse("<masterKey>material</masterKey>"),
            new DataProtectionKek(version, new byte[32])).ToString(SaveOptions.DisableFormatting);

        var oldest = DataProtectionKekEnvelope.OldestReferencedVersion(
            ["<key><masterKey>plain</masterKey></key>", Wrapped("bao:reeve/kek#key@10"), Wrapped("bao:reeve/kek#key@2")]);

        oldest.Should().Be("bao:reeve/kek#key@2");
    }

    [Fact]
    public void Oldest_version_read_in_a_later_diagnostics_pass_sees_a_row_written_with_an_older_kek()
    {
        static string Wrapped(string version) => DataProtectionKekEnvelope.Wrap(
            XElement.Parse("<masterKey>material</masterKey>"), new DataProtectionKek(version, new byte[32]))
            .ToString(SaveOptions.DisableFormatting);
        var rows = new List<string?> { Wrapped("bao:reeve/kek#key@10") };
        DataProtectionKekEnvelope.OldestReferencedVersion(rows).Should().Be("bao:reeve/kek#key@10");

        rows.Add(Wrapped("bao:reeve/kek#key@2"));

        DataProtectionKekEnvelope.OldestReferencedVersion(rows).Should().Be("bao:reeve/kek#key@2");
    }

    [Fact]
    public async Task Data_protection_xml_encryptor_round_trips_through_its_registered_decryptor()
    {
        var encodedKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DataProtection:Kek"] = encodedKey, ["DataProtection:SecretSettingsResolved"] = "true" }).Build();
        var context = new DataProtectionKekContext(configuration, Substitute.For<ISecretResolver>(), new KnownSecretRegistry());
        await context.InitializeAsync();
        var original = XElement.Parse("<masterKey><value>protected bytes</value></masterKey>");

        var encrypted = context.CreateEncryptor().Encrypt(original);
        var services = new ServiceCollection();
        services.AddSingleton(context);
        using var provider = services.BuildServiceProvider();
        var decrypted = new DataProtectionKekXmlDecryptor(provider).Decrypt(encrypted.EncryptedElement);

        encrypted.DecryptorType.Should().Be(typeof(DataProtectionKekXmlDecryptor));
        decrypted.Should().BeEquivalentTo(original);
    }

    [Fact]
    public async Task Kek_context_requires_the_host_secret_resolution_layer()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek_REF"] = "vault:path#key"
        }).Build();
        var context = new DataProtectionKekContext(configuration, Substitute.For<ISecretResolver>(), new KnownSecretRegistry());

        Func<Task> initialize = () => context.InitializeAsync();

        await initialize.Should().ThrowAsync<InvalidOperationException>().WithMessage("*secret configuration layer*");
    }

    [Fact]
    public async Task Data_protection_round_trip_survives_wrapping_and_removes_plaintext_master_key()
    {
        var oldSource = Convert.ToBase64String(Enumerable.Repeat((byte)19, 32).ToArray());
        var newSource = Convert.ToBase64String(Enumerable.Repeat((byte)20, 32).ToArray());
        var oldConfiguration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DataProtection:Kek"] = oldSource, ["DataProtection:SecretSettingsResolved"] = "true" }).Build();
        var rotatedConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = newSource,
            ["DataProtection:KekPrevious"] = oldSource,
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var resolver = Substitute.For<ISecretResolver>();
        var oldContext = new DataProtectionKekContext(oldConfiguration, resolver, new KnownSecretRegistry());
        var rotatedContext = new DataProtectionKekContext(rotatedConfiguration, resolver, new KnownSecretRegistry());
        await oldContext.InitializeAsync();
        await rotatedContext.InitializeAsync();
        var repository = new MemoryXmlRepository();
        using var plainServices = CreatePlainDataProtectionServices(repository);
        var plainProtector = plainServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("round-trip");
        const string secret = "existing protected value";
        var ciphertext = plainProtector.Protect(secret);
        var plaintextXml = repository.Elements.Single().ToString(SaveOptions.DisableFormatting);
        plaintextXml.Should().Contain("<masterKey");
        var wrapped = DataProtectionKeyXmlRewriter.Rewrite(plaintextXml, oldContext.Current, oldContext.Find);
        var rotated = DataProtectionKeyXmlRewriter.Rewrite(wrapped.Xml, rotatedContext.Current, rotatedContext.Find);
        repository.Replace(XElement.Parse(rotated.Xml));
        wrapped.Changed.Should().BeTrue();
        rotated.Changed.Should().BeTrue();
        var rotatedXml = XElement.Parse(rotated.Xml);
        var keyId = (string)rotatedXml.Attribute("id")!;
        rotatedXml.Descendants().Single(element => element.Name.LocalName == "encryptedDescriptor")
            .Attribute("keyId")!.Value.Should().Be(keyId);
        rotatedXml.Descendants().Single(element => element.Name.LocalName == "encryptedSecret")
            .Attribute("decryptorType")!.Value.Should().Be(DataProtectionKekXmlDecryptor.RecordedTypeName);

        using var wrappedServices = CreateDataProtectionServices(repository, rotatedContext);
        var wrappedProtector = wrappedServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("round-trip");
        wrappedProtector.Unprotect(ciphertext).Should().Be(secret);
        repository.Elements.Should().ContainSingle().Which.ToString(SaveOptions.DisableFormatting)
            .Should().Contain("encryptedDescriptor").And.NotContain("<masterKey");
        wrappedServices.GetRequiredService<IKeyManager>().GetAllKeys().Should().ContainSingle().Which.CreateEncryptor().Should().NotBeNull();
    }

    [Fact]
    public void Registered_data_protection_options_install_the_kek_encryptor_for_a_configured_source()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = Convert.ToBase64String(new byte[32]),
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<ISecretResolver>());
        services.AddSingleton(new KnownSecretRegistry());
        services.AddDataProtectionKekEncryptor();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlEncryptor
            .Should().BeOfType<DataProtectionKekXmlEncryptor>();
    }

    [Fact]
    public async Task Registered_repository_binds_data_protection_created_keys_before_a_fresh_host_reads_them()
    {
        var repository = new MemoryXmlRepository();
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)52, 32).ToArray());
        var (firstHost, firstContext) = CreateRegisteredDataProtectionHost(repository, key);
        string ciphertext;
        using (firstHost)
        {
            await firstContext.InitializeAsync();
            ciphertext = firstHost.GetRequiredService<IDataProtectionProvider>().CreateProtector("registered-write").Protect("registered-value");
        }

        var stored = repository.Elements.Single(element => element.Name.LocalName == "key");
        stored.Descendants().Single(element => element.Name.LocalName == "encryptedDescriptor")
            .Attribute("keyId")!.Value.Should().Be(stored.Attribute("id")!.Value);

        var (secondHost, secondContext) = CreateRegisteredDataProtectionHost(repository, key);
        using (secondHost)
        {
            await secondContext.InitializeAsync();
            secondHost.GetRequiredService<IDataProtectionProvider>().CreateProtector("registered-write")
                .Unprotect(ciphertext).Should().Be("registered-value");
        }
    }

    [Fact]
    public async Task Registered_repository_rejects_a_key_row_moved_to_a_different_id()
    {
        var repository = new MemoryXmlRepository();
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)53, 32).ToArray());
        var (firstHost, firstContext) = CreateRegisteredDataProtectionHost(repository, key);
        using (firstHost)
        {
            await firstContext.InitializeAsync();
            _ = firstHost.GetRequiredService<IDataProtectionProvider>().CreateProtector("registered-move").Protect("value");
        }
        var moved = new XElement(repository.Elements.Single(element => element.Name.LocalName == "key"));
        moved.SetAttributeValue("id", Guid.NewGuid().ToString());
        repository.Replace(moved);

        var (secondHost, secondContext) = CreateRegisteredDataProtectionHost(repository, key);
        using (secondHost)
        {
            await secondContext.InitializeAsync();
            Action read = () => secondHost.GetRequiredService<IKeyManager>().GetAllKeys();
            read.Should().Throw<InvalidOperationException>().WithMessage("*does not match its XML repository row*");
        }
    }

    [Fact]
    public void Data_protection_resolves_recorded_type_and_writes_its_own_recorded_type_name()
    {
        var typeName = DataProtectionKekXmlDecryptor.RecordedTypeName;
        var resolved = Type.GetType(typeName, throwOnError: true);
        var currentVersion = typeof(DataProtectionKekXmlDecryptor).Assembly.GetName().Version!;
        var lowerVersion = new Version(Math.Max(0, currentVersion.Major - 1), 0, 0, 0);
        var lowerVersionTypeName = typeName.Replace($"Version={currentVersion}", $"Version={lowerVersion}", StringComparison.Ordinal);
        var compatible = Type.GetType(lowerVersionTypeName, throwOnError: false);

        resolved.Should().Be(typeof(DataProtectionKekXmlDecryptor));
        compatible.Should().Be(typeof(DataProtectionKekXmlDecryptor));
    }

    [Fact]
    public async Task Provider_rotation_fetches_the_recorded_version_from_the_recorded_reference()
    {
        var currentValue = Convert.ToBase64String(Enumerable.Repeat((byte)31, 32).ToArray());
        var previousValue = Convert.ToBase64String(Enumerable.Repeat((byte)32, 32).ToArray());
        var reference = "home-bao:reeve/current#kek";
        var previousReference = "home-bao:reeve/previous#kek";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = reference,
            ["DataProtection:KekSource"] = "reference",
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            Task.FromResult(call.ArgAt<string>(0).Contains("previous", StringComparison.Ordinal) || call.ArgAt<string>(0).EndsWith("@4", StringComparison.Ordinal)
                ? new SecretValue(previousValue, "4") : new SecretValue(currentValue, "5")));
        var context = new DataProtectionKekContext(configuration, resolver, new KnownSecretRegistry());

        await context.InitializeAsync();
        var previous = context.Find(previousReference + "@4");

        previous!.Version.Should().Be(previousReference + "@4");
        previous.Key.Should().Equal(Enumerable.Repeat((byte)32, 32));
        await resolver.Received(1).ResolveAsync(previousReference + "@4", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Previous_provider_source_records_the_version_returned_by_its_resolver()
    {
        var previousReference = "home-bao:reeve/previous#kek";
        var previousValue = Convert.ToBase64String(Enumerable.Repeat((byte)32, 32).ToArray());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:KekPrevious"] = previousReference,
            ["DataProtection:KekPreviousSource"] = "reference",
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(previousReference, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretValue(previousValue, "4")));
        var knownSecrets = new KnownSecretRegistry();
        var context = new DataProtectionKekContext(configuration, resolver, knownSecrets);

        await context.InitializeAsync();

        context.Find(previousReference + "@4")!.Version.Should().Be(previousReference + "@4");
        knownSecrets.Mask(previousValue).Should().Be("***");
        await resolver.Received(1).ResolveAsync(previousReference, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Previous_provider_reference_enables_fetching_an_uncached_historical_version()
    {
        var currentValue = Convert.ToBase64String(Enumerable.Repeat((byte)44, 32).ToArray());
        var previousValue = Convert.ToBase64String(Enumerable.Repeat((byte)45, 32).ToArray());
        const string previousReference = "home-bao:reeve/previous#kek";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = currentValue,
            ["DataProtection:KekPrevious"] = previousReference,
            ["DataProtection:KekPreviousSource"] = "reference",
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(previousReference, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretValue(previousValue, "5")));
        resolver.ResolveAsync(previousReference + "@4", Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretValue(previousValue, "4")));
        var context = new DataProtectionKekContext(configuration, resolver, new KnownSecretRegistry());

        await context.InitializeAsync();

        context.Find(previousReference + "@4")!.Version.Should().Be(previousReference + "@4");
        await resolver.Received(1).ResolveAsync(previousReference + "@4", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_value_source_that_looks_like_a_provider_reference_is_not_resolved_as_one()
    {
        const string value = "home-bao:reeve/dataprotection#kek";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = value,
            ["DataProtection:KekSource"] = "value",
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var resolver = Substitute.For<ISecretResolver>();
        var context = new DataProtectionKekContext(configuration, resolver, new KnownSecretRegistry());

        Func<Task> initialize = () => context.InitializeAsync();

        await initialize.Should().ThrowAsync<InvalidOperationException>().WithMessage("*base64*");
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
    }

    [Fact]
    public async Task A_file_key_version_missing_under_a_provider_current_refuses_with_file_key_guidance()
    {
        var providerValue = Convert.ToBase64String(Enumerable.Repeat((byte)63, 32).ToArray());
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretValue(providerValue, "5")));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = "home-bao:reeve/dataprotection#kek",
            ["DataProtection:KekSource"] = "reference",
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var context = new DataProtectionKekContext(configuration, resolver, new KnownSecretRegistry());
        await context.InitializeAsync();
        var keyXml = "<key id=\"stored-id\"><descriptor><masterKey requiresEncryption=\"true\"><value>material</value></masterKey></descriptor></key>";
        var oldFileKey = new DataProtectionKek("file:" + new string('A', 64), Enumerable.Repeat((byte)64, 32).ToArray());
        var wrapped = DataProtectionKeyXmlRewriter.Rewrite(keyXml, oldFileKey, _ => oldFileKey).Xml;

        Action rewrap = () => DataProtectionKeyXmlRewriter.Rewrite(wrapped, context.Current, context.Find);

        rewrap.Should().Throw<InvalidOperationException>().WithMessage("*file KEK is unavailable*");
    }

    [Fact]
    public void Encrypted_descriptor_authentication_changes_when_its_key_id_is_relabelled()
    {
        var key = new DataProtectionKek("v1", Enumerable.Repeat((byte)61, 32).ToArray());
        var wrapped = DataProtectionKekEnvelope.Wrap(XElement.Parse("<descriptor>secret</descriptor>"), key, "key-one");
        wrapped.DescendantsAndSelf().Single(element => element.Name.LocalName == "encryptedDescriptor").SetAttributeValue("keyId", "key-two");

        Action unwrap = () => DataProtectionKekEnvelope.Unwrap(wrapped, _ => key, "key-two");

        unwrap.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Rewriter_refuses_to_rebind_a_wrapped_descriptor_moved_to_another_xml_key_id()
    {
        var key = new DataProtectionKek("file:bound", Enumerable.Repeat((byte)62, 32).ToArray());
        const string original = "<key id=\"row-one\"><descriptor><masterKey requiresEncryption=\"true\"><value>secret</value></masterKey></descriptor></key>";
        var wrapped = DataProtectionKeyXmlRewriter.Rewrite(original, key, _ => key).Xml;
        var moved = XElement.Parse(wrapped);
        moved.SetAttributeValue("id", "row-two");

        Action rebind = () => DataProtectionKeyXmlRewriter.Rewrite(moved.ToString(SaveOptions.DisableFormatting), key, _ => key);

        rebind.Should().Throw<InvalidOperationException>().WithMessage("*does not match its row*");
    }

    [Fact]
    public void Rewriter_leaves_master_key_elements_outside_a_key_row_untouched()
    {
        const string xml = "<archive><descriptor><masterKey requiresEncryption=\"true\"><value>secret</value></masterKey></descriptor></archive>";
        var key = new DataProtectionKek("file:strict-row", new byte[32]);

        var result = DataProtectionKeyXmlRewriter.Rewrite(xml, key, _ => key);

        result.Should().Be(new RewrittenDataProtectionKey(xml, false));
    }

    [Fact]
    public void Runtime_repository_rejects_a_wrapped_key_with_an_empty_row_id()
    {
        var key = new DataProtectionKek("file:empty-id", Enumerable.Repeat((byte)67, 32).ToArray());
        var xml = "<key><descriptor><masterKey requiresEncryption=\"true\"><value>secret</value></masterKey></descriptor></key>";
        var wrapped = XElement.Parse(DataProtectionKeyXmlRewriter.Rewrite(xml, key, _ => key).Xml);
        var repository = new MemoryXmlRepository();
        repository.Replace(wrapped);

        Action read = () => new DataProtectionKekXmlRepository(repository,
            new DataProtectionKekContext(ResolvedConfiguration(), Substitute.For<ISecretResolver>(), new KnownSecretRegistry())).GetAllElements();

        read.Should().Throw<InvalidOperationException>().WithMessage("*does not match its XML repository row*");
    }

    [Fact]
    public void Runtime_repository_rejects_a_wrapped_descriptor_without_a_key_id_attribute()
    {
        var key = new DataProtectionKek("file:missing-id", Enumerable.Repeat((byte)68, 32).ToArray());
        const string xml = "<key id=\"row-id\"><descriptor><masterKey requiresEncryption=\"true\"><value>secret</value></masterKey></descriptor></key>";
        var wrapped = XElement.Parse(DataProtectionKeyXmlRewriter.Rewrite(xml, key, _ => key).Xml);
        wrapped.Descendants().Single(element => element.Name.LocalName == "encryptedDescriptor").Attribute("keyId")!.Remove();
        var repository = new MemoryXmlRepository();
        repository.Replace(wrapped);

        Action read = () => new DataProtectionKekXmlRepository(repository,
            new DataProtectionKekContext(ResolvedConfiguration(), Substitute.For<ISecretResolver>(), new KnownSecretRegistry())).GetAllElements();

        read.Should().Throw<InvalidOperationException>().WithMessage("*does not match its XML repository row*");
    }

    [Fact]
    public async Task Provider_fetch_failure_preserves_the_reason_and_stops_the_decrypt_path()
    {
        var currentValue = Convert.ToBase64String(new byte[32]);
        const string reference = "home-bao:reeve/dataprotection#kek";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = reference,
            ["DataProtection:KekSource"] = "reference",
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(reference, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretValue(currentValue, "5")));
        resolver.ResolveAsync(reference + "@4", Arg.Any<CancellationToken>()).Returns<Task<SecretValue>>(_ =>
            throw new SecretProviderException(SecretProviderFailureKind.Forbidden, "access denied"));
        var context = new DataProtectionKekContext(configuration, resolver, new KnownSecretRegistry());
        await context.InitializeAsync();

        Action resolve = () => context.Find(reference + "@4");

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*Forbidden*access denied*");
    }

    [Fact]
    public void Startup_readability_decision_refuses_a_key_manager_that_skipped_a_wrapped_key()
    {
        var expectedId = Guid.NewGuid();
        var manager = Substitute.For<IKeyManager>();
        manager.GetAllKeys().Returns([]);

        Action validate = () => DataProtectionKeyRingReadability.Validate(manager, new HashSet<Guid> { expectedId });

        validate.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{expectedId}*prevent creation of a replacement key*");
        manager.DidNotReceive().CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public void Startup_readability_decision_activates_each_non_revoked_key()
    {
        var key = Substitute.For<IKey>();
        key.KeyId.Returns(Guid.NewGuid());
        key.IsRevoked.Returns(false);
        key.When(item => item.CreateEncryptor()).Do(_ => throw new CryptographicException("bad descriptor"));
        var manager = Substitute.For<IKeyManager>();
        manager.GetAllKeys().Returns([key]);

        Action validate = () => DataProtectionKeyRingReadability.Validate(manager, new HashSet<Guid> { key.KeyId });

        validate.Should().Throw<InvalidOperationException>().WithMessage("*could not decrypt key*");
        manager.DidNotReceive().CreateNewKey(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>());
    }

    [Fact]
    public void Startup_readability_decision_rejects_a_null_encryptor()
    {
        var key = Substitute.For<IKey>();
        key.KeyId.Returns(Guid.NewGuid());
        key.IsRevoked.Returns(false);
        key.CreateEncryptor().Returns((Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.IAuthenticatedEncryptor)null!);
        var manager = Substitute.For<IKeyManager>();
        manager.GetAllKeys().Returns([key]);

        Action validate = () => DataProtectionKeyRingReadability.Validate(manager, new HashSet<Guid> { key.KeyId });

        validate.Should().Throw<InvalidOperationException>().WithMessage("*could not decrypt key*");
    }

    [Fact]
    public async Task Runtime_repository_rejects_a_wrapped_descriptor_moved_to_another_key_id()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = Convert.ToBase64String(Enumerable.Repeat((byte)81, 32).ToArray()),
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var context = new DataProtectionKekContext(configuration, Substitute.For<ISecretResolver>(), new KnownSecretRegistry());
        await context.InitializeAsync();
        var xml = "<key id=\"original\"><descriptor><masterKey requiresEncryption=\"true\"><value>secret</value></masterKey></descriptor></key>";
        var valid = DataProtectionKeyXmlRewriter.Rewrite(xml, context.Current, context.Find);
        var moved = XElement.Parse(valid.Xml);
        moved.SetAttributeValue("id", "other");
        var repository = new MemoryXmlRepository();
        repository.Replace(moved);

        Action read = () => new DataProtectionKekXmlRepository(repository, context).GetAllElements();

        read.Should().Throw<InvalidOperationException>().WithMessage("*does not match its XML repository row*");
    }

    [Fact]
    public void Key_xml_wrap_preserves_key_id_and_plaintext_descriptor_readback()
    {
        var keyXml = "<key id=\"key-id\"><descriptor><masterKey requiresEncryption=\"true\"><value>secret-key-material</value></masterKey></descriptor></key>";
        var kek = new DataProtectionKek("file:old", Enumerable.Repeat((byte)5, 32).ToArray());

        var rewritten = DataProtectionKeyXmlRewriter.Rewrite(keyXml, kek, _ => null);
        var parsed = XElement.Parse(rewritten.Xml);

        rewritten.Changed.Should().BeTrue();
        ((string?)parsed.Attribute("id")).Should().Be("key-id");
        DataProtectionKekEnvelope.Unwrap(parsed.Descendants().Single(element => element.Name.LocalName == "encryptedSecret"), _ => kek)
            .Should().BeEquivalentTo(XElement.Parse("<masterKey requiresEncryption=\"true\"><value>secret-key-material</value></masterKey>"));
    }

    [Theory]
    [InlineData("<revocation><revokedKey id=\"key-id\" /></revocation>")]
    [InlineData("not xml")]
    [InlineData("<key id=\"key-id\"><descriptor><encryptedSecret decryptorType=\"Other\"><ciphertext>opaque</ciphertext></encryptedSecret></descriptor></key>")]
    public void Non_plaintext_data_protection_rows_are_preserved_with_or_without_a_kek(string xml)
    {
        var key = new DataProtectionKek("file:stable", new byte[32]);

        var withoutKek = DataProtectionKeyXmlRewriter.Rewrite(xml, null, _ => null);
        var withKek = DataProtectionKeyXmlRewriter.Rewrite(xml, key, _ => null);

        withoutKek.Should().Be(new RewrittenDataProtectionKey(xml, false));
        withKek.Should().Be(new RewrittenDataProtectionKey(xml, false));
    }

    [Fact]
    public void Existing_wrapped_key_refuses_without_a_readable_matching_kek()
    {
        var keyXml = "<key id=\"stable\"><descriptor><masterKey requiresEncryption=\"true\"><value>key</value></masterKey></descriptor></key>";
        var key = new DataProtectionKek("file:prior", Enumerable.Repeat((byte)3, 32).ToArray());
        var wrapped = DataProtectionKeyXmlRewriter.Rewrite(keyXml, key, _ => null).Xml;

        Action missing = () => DataProtectionKeyXmlRewriter.Rewrite(wrapped, null, _ => null);
        Action wrong = () => DataProtectionKeyXmlRewriter.Rewrite(wrapped,
            new DataProtectionKek("file:wrong", Enumerable.Repeat((byte)4, 32).ToArray()), _ => null);

        missing.Should().Throw<InvalidOperationException>().WithMessage("*file KEK*").Which.Message.Should().NotContain("file:prior");
        wrong.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Existing_key_xml_is_idempotent_and_rotation_rewraps_with_readback()
    {
        var keyXml = "<key id=\"stable\"><descriptor><masterKey requiresEncryption=\"true\"><value>key</value></masterKey></descriptor></key>";
        var old = new DataProtectionKek("vault:4", Enumerable.Repeat((byte)7, 32).ToArray());
        var current = new DataProtectionKek("vault:5", Enumerable.Repeat((byte)8, 32).ToArray());
        var first = DataProtectionKeyXmlRewriter.Rewrite(keyXml, old, _ => null);
        var unchanged = DataProtectionKeyXmlRewriter.Rewrite(first.Xml, old, _ => old);
        var rotated = DataProtectionKeyXmlRewriter.Rewrite(first.Xml, current, version => version == old.Version ? old : null);

        unchanged.Changed.Should().BeFalse();
        rotated.Changed.Should().BeTrue();
        XElement.Parse(rotated.Xml).Attribute("id")!.Value.Should().Be("stable");
        DataProtectionKekEnvelope.ReadVersion(XElement.Parse(rotated.Xml).Descendants().Single(element => element.Name.LocalName == "encryptedSecret")).Should().Be(current.Version);
    }

    [Fact]
    public void Wrapped_descriptor_reads_back_only_with_the_recorded_key_version()
    {
        var original = XElement.Parse("<descriptor><key>original material</key></descriptor>");
        var first = new DataProtectionKek("v1", Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        var wrongKey = new DataProtectionKek("v1", Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());

        var wrapped = DataProtectionKekEnvelope.Wrap(original, first);
        var readBack = DataProtectionKekEnvelope.Unwrap(wrapped, version => version == "v1" ? first : null);

        readBack.Should().BeEquivalentTo(original);
        Action wrong = () => DataProtectionKekEnvelope.Unwrap(wrapped, _ => wrongKey);
        wrong.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Wrapped_descriptor_refuses_when_its_recorded_key_is_unavailable()
    {
        var original = XElement.Parse("<descriptor>protected</descriptor>");
        var kek = new DataProtectionKek("v7", new byte[32]);
        var wrapped = DataProtectionKekEnvelope.Wrap(original, kek);

        Action missing = () => DataProtectionKekEnvelope.Unwrap(wrapped, _ => null);

        missing.Should().Throw<InvalidOperationException>().WithMessage("*v7*");
    }

    [Fact]
    public void Wrapping_again_under_same_key_is_idempotent_and_new_version_rotates_in_place()
    {
        var original = XElement.Parse("<descriptor>same key id</descriptor>");
        var first = new DataProtectionKek("v1", new byte[32]);
        var second = new DataProtectionKek("v2", Enumerable.Repeat((byte)4, 32).ToArray());
        var wrapped = DataProtectionKekEnvelope.Wrap(original, first);

        var unchanged = DataProtectionKekEnvelope.Rewrap(wrapped, first, _ => first);
        var rotated = DataProtectionKekEnvelope.Rewrap(wrapped, second, version => version == "v1" ? first : null);

        unchanged.Should().BeEquivalentTo(wrapped);
        DataProtectionKekEnvelope.Unwrap(rotated, _ => second).Should().BeEquivalentTo(original);
    }

    private static ServiceProvider CreateDataProtectionServices(MemoryXmlRepository repository, DataProtectionKekContext context)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(context);
        services.AddSingleton<IXmlRepository>(repository);
        services.AddDataProtection().SetApplicationName("Reeve.Tests");
        services.Configure<KeyManagementOptions>(options =>
        {
            options.XmlRepository = repository;
            options.XmlEncryptor = context.CreateEncryptor();
        });
        return services.BuildServiceProvider();
    }

    private static (ServiceProvider Provider, DataProtectionKekContext Context) CreateRegisteredDataProtectionHost(MemoryXmlRepository repository, string key)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:Kek"] = key,
            ["DataProtection:SecretSettingsResolved"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<ISecretResolver>());
        services.AddSingleton(new KnownSecretRegistry());
        services.AddDataProtection().SetApplicationName("Reeve.RegisteredKekTests");
        services.Configure<KeyManagementOptions>(options => options.XmlRepository = repository);
        services.AddDataProtectionKekEncryptor();
        var provider = services.BuildServiceProvider();
        return (provider, provider.GetRequiredService<DataProtectionKekContext>());
    }

    private static IConfiguration ResolvedConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["DataProtection:SecretSettingsResolved"] = "true" }).Build();

    private static ServiceProvider CreatePlainDataProtectionServices(MemoryXmlRepository repository)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IXmlRepository>(repository);
        services.AddDataProtection().SetApplicationName("Reeve.Tests");
        services.Configure<KeyManagementOptions>(options => options.XmlRepository = repository);
        return services.BuildServiceProvider();
    }

    private sealed class MemoryXmlRepository : IXmlRepository
    {
        private readonly List<XElement> elements = [];
        public IReadOnlyCollection<XElement> Elements => elements;
        public IReadOnlyCollection<XElement> GetAllElements() => elements.Select(element => new XElement(element)).ToArray();
        public void StoreElement(XElement element, string friendlyName) => elements.Add(new XElement(element));
        public void Replace(XElement element)
        {
            elements.Clear();
            elements.Add(new XElement(element));
        }
    }
}
