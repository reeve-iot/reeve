using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class Socks5WireTests
{
    private const string AllowedBytesMessage =
        "The client sent a domain name with a byte that is not allowed in a host name.";

    private const string ClosedInsideMessage = "The client closed the connection inside a SOCKS message.";

    [Fact]
    public async Task A_greeting_that_offers_password_authentication_is_recognised()
    {
        var offered = await Socks5Wire.ReadGreetingAsync(Stream(0x05, 0x02, 0x00, 0x02), CancellationToken.None);

        offered.Should().BeTrue();
    }

    [Fact]
    public async Task A_greeting_that_offers_only_no_authentication_is_not()
    {
        var offered = await Socks5Wire.ReadGreetingAsync(Stream(0x05, 0x01, 0x00), CancellationToken.None);

        offered.Should().BeFalse();
    }

    [Fact]
    public async Task A_greeting_of_another_version_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadGreetingAsync(Stream(0x04, 0x01, 0x02), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client did not speak SOCKS version 5.");
    }

    [Fact]
    public async Task A_greeting_without_methods_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadGreetingAsync(Stream(0x05, 0x00), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client offered no authentication method.");
    }

    [Fact]
    public async Task A_greeting_that_ends_early_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadGreetingAsync(Stream(0x05, 0x02, 0x00), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage(ClosedInsideMessage);
    }

    [Theory]
    [InlineData(true, 0x02)]
    [InlineData(false, 0xFF)]
    public async Task The_chosen_method_is_written_in_two_bytes(bool passwordAuthentication, byte method)
    {
        using var output = new MemoryStream();

        await Socks5Wire.WriteMethodAsync(output, passwordAuthentication, CancellationToken.None);

        output.ToArray().Should().Equal(0x05, method);
    }

    [Fact]
    public async Task Credentials_are_read_as_bytes()
    {
        var user = new byte[] { 0x61, 0xC3, 0xA9, 0xFF };
        var password = new byte[] { 0x80, 0x00, 0x7F };
        var stream = Stream([0x01, (byte)user.Length, .. user, (byte)password.Length, .. password]);

        var credentials = await Socks5Wire.ReadCredentialsAsync(stream, CancellationToken.None);

        credentials.Username.Should().Equal(user);
        credentials.Password.Should().Equal(password);
    }

    [Fact]
    public async Task Credentials_with_an_empty_password_are_read()
    {
        var credentials = await Socks5Wire.ReadCredentialsAsync(
            Stream(0x01, 0x01, 0x61, 0x00),
            CancellationToken.None);

        credentials.Username.Should().Equal(0x61);
        credentials.Password.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Credentials_of_another_sub_negotiation_version_are_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadCredentialsAsync(Stream(0x02, 0x01, 0x61, 0x01, 0x62), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client did not speak version 1 of the username and password negotiation.");
    }

    [Fact]
    public async Task Credentials_with_an_empty_user_name_are_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadCredentialsAsync(Stream(0x01, 0x00, 0x01, 0x62), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client sent an empty user name.");
    }

    [Fact]
    public async Task Credentials_that_end_early_are_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadCredentialsAsync(Stream(0x01, 0x03, 0x61, 0x62), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage(ClosedInsideMessage);
    }

    [Theory]
    [InlineData(true, 0x00)]
    [InlineData(false, 0x01)]
    public async Task The_authentication_verdict_is_written_in_two_bytes(bool accepted, byte status)
    {
        using var output = new MemoryStream();

        await Socks5Wire.WriteAuthenticationAsync(output, accepted, CancellationToken.None);

        output.ToArray().Should().Equal(0x01, status);
    }

    [Fact]
    public async Task A_connect_to_a_name_keeps_the_name_as_sent()
    {
        var request = await Socks5Wire.ReadRequestAsync(Domain(0x01, "first.invalid", 443), CancellationToken.None);

        request.Should().Be(new Socks5Request(true, "first.invalid", 443));
    }

    [Fact]
    public async Task A_connect_to_an_IPv4_address_is_dotted()
    {
        var request = await Socks5Wire.ReadRequestAsync(
            Stream(0x05, 0x01, 0x00, 0x01, 192, 0, 2, 7, 0x1F, 0x90),
            CancellationToken.None);

        request.Should().Be(new Socks5Request(true, "192.0.2.7", 8080));
    }

    [Fact]
    public async Task A_connect_to_an_IPv6_address_is_bracketed()
    {
        var address = new byte[16];
        address[15] = 1;
        var stream = Stream([0x05, 0x01, 0x00, 0x04, .. address, 0x00, 0x50]);

        var request = await Socks5Wire.ReadRequestAsync(stream, CancellationToken.None);

        request.Should().Be(new Socks5Request(true, "[::1]", 80));
    }

    [Fact]
    public async Task A_bind_request_is_read_as_not_connect()
    {
        var request = await Socks5Wire.ReadRequestAsync(Domain(0x02, "first.invalid", 443), CancellationToken.None);

        request.IsConnect.Should().BeFalse();
        request.Host.Should().Be("first.invalid");
    }

    [Fact]
    public async Task A_request_of_another_version_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(
            Stream(0x04, 0x01, 0x00, 0x01, 192, 0, 2, 7, 0x00, 0x50),
            CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client did not speak SOCKS version 5.");
    }

    [Fact]
    public async Task A_request_with_a_reserved_byte_that_is_not_zero_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(
            Stream(0x05, 0x01, 0x01, 0x01, 192, 0, 2, 7, 0x00, 0x50),
            CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client set the reserved byte of a request.");
    }

    [Fact]
    public async Task A_name_with_a_control_byte_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(Domain(0x01, "first\u0001.invalid", 443), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage(AllowedBytesMessage);
    }

    [Fact]
    public async Task A_name_with_a_byte_above_ASCII_is_a_protocol_error()
    {
        var stream = Stream(0x05, 0x01, 0x00, 0x03, 0x02, 0xC3, 0xA9, 0x01, 0xBB);

        var read = () => Socks5Wire.ReadRequestAsync(stream, CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage(AllowedBytesMessage);
    }

    [Fact]
    public async Task A_name_with_the_delete_byte_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(Domain(0x01, "first\u007F.invalid", 443), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage(AllowedBytesMessage);
    }

    [Fact]
    public async Task An_empty_name_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(Stream(0x05, 0x01, 0x00, 0x03, 0x00, 0x01, 0xBB), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client sent an empty host name.");
    }

    [Fact]
    public async Task An_unknown_address_type_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(
            Stream(0x05, 0x01, 0x00, 0x09, 0x01, 0x02, 0x03, 0x04, 0x00, 0x50),
            CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client sent an unknown address type.");
    }

    [Fact]
    public async Task A_stream_that_ends_inside_a_request_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(Stream(0x05, 0x01, 0x00, 0x01, 192, 0), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage(ClosedInsideMessage);
    }

    [Fact]
    public async Task A_stream_that_ends_before_a_request_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(Stream(), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage(ClosedInsideMessage);
    }

    [Theory]
    [InlineData(nameof(Socks5Reply.Succeeded), 0x00)]
    [InlineData(nameof(Socks5Reply.GeneralFailure), 0x01)]
    [InlineData(nameof(Socks5Reply.NotAllowed), 0x02)]
    [InlineData(nameof(Socks5Reply.NetworkUnreachable), 0x03)]
    [InlineData(nameof(Socks5Reply.HostUnreachable), 0x04)]
    [InlineData(nameof(Socks5Reply.ConnectionRefused), 0x05)]
    [InlineData(nameof(Socks5Reply.CommandNotSupported), 0x07)]
    [InlineData(nameof(Socks5Reply.AddressTypeNotSupported), 0x08)]
    public async Task Each_reply_is_ten_bytes_with_its_code(string reply, byte code)
    {
        using var output = new MemoryStream();

        await Socks5Wire.WriteReplyAsync(output, Enum.Parse<Socks5Reply>(reply), CancellationToken.None);

        output.ToArray().Should().Equal(0x05, code, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00);
    }

    [Fact]
    public void Every_reply_member_is_pinned_by_the_reply_test()
    {
        Enum.GetValues<Socks5Reply>().Should().HaveCount(8);
    }

    [Theory]
    [InlineData("127.1")]
    [InlineData("0x7f.1")]
    [InlineData("2130706433")]
    [InlineData("127.0.0.1")]
    public async Task A_domain_that_parses_as_an_address_is_a_protocol_error(string name)
    {
        var read = () => Socks5Wire.ReadRequestAsync(Domain(0x01, name, 443), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client sent an address as a domain name.");
    }

    [Theory]
    [InlineData(" first.invalid")]
    [InlineData("[first.invalid]")]
    [InlineData("first.invalid/")]
    [InlineData("user@first.invalid")]
    [InlineData("first.invalid:443")]
    [InlineData("[::1]")]
    [InlineData("fe80::1%251")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task A_domain_with_a_byte_outside_the_host_name_alphabet_is_a_protocol_error(string name)
    {
        var read = () => Socks5Wire.ReadRequestAsync(Domain(0x01, name, 443), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage(AllowedBytesMessage);
    }

    [Theory]
    [InlineData("First.Invalid")]
    [InlineData("first.invalid.")]
    public async Task A_mixed_case_name_and_one_trailing_dot_are_kept_as_sent(string name)
    {
        var request = await Socks5Wire.ReadRequestAsync(Domain(0x01, name, 443), CancellationToken.None);

        request.Host.Should().Be(name);
    }

    [Fact]
    public async Task A_name_of_255_bytes_is_accepted()
    {
        var name = new string('a', 255);

        var request = await Socks5Wire.ReadRequestAsync(Domain(0x01, name, 443), CancellationToken.None);

        request.Host.Should().Be(name);
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x03)]
    [InlineData(0x04)]
    public async Task A_request_for_port_0_is_a_protocol_error(byte addressType)
    {
        var address = addressType switch
        {
            0x01 => new byte[] { 192, 0, 2, 7 },
            0x03 => [0x01, 0x61],
            _ => new byte[16],
        };
        var stream = Stream([0x05, 0x01, 0x00, addressType, .. address, 0x00, 0x00]);

        var read = () => Socks5Wire.ReadRequestAsync(stream, CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage("The client asked for port 0.");
    }

    [Fact]
    public async Task A_name_cut_short_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(
            Stream(0x05, 0x01, 0x00, 0x03, 0x0A, 0x61, 0x62),
            CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage(ClosedInsideMessage);
    }

    [Fact]
    public async Task Credentials_that_end_before_the_password_length_are_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadCredentialsAsync(Stream(0x01, 0x01, 0x61), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>()).WithMessage(ClosedInsideMessage);
    }

    [Fact]
    public async Task An_IPv4_mapped_IPv6_address_keeps_its_mapped_form()
    {
        var address = new byte[16];
        address[10] = 0xFF;
        address[11] = 0xFF;
        address[12] = 127;
        address[15] = 1;
        var stream = Stream([0x05, 0x01, 0x00, 0x04, .. address, 0x00, 0x50]);

        var request = await Socks5Wire.ReadRequestAsync(stream, CancellationToken.None);

        request.Host.Should().Be("[::ffff:127.0.0.1]");
    }

    [Fact]
    public async Task An_uncompressed_IPv6_address_is_written_compressed()
    {
        byte[] address = [0x20, 0x01, 0x0D, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x07];
        var stream = Stream([0x05, 0x01, 0x00, 0x04, .. address, 0x00, 0x50]);

        var request = await Socks5Wire.ReadRequestAsync(stream, CancellationToken.None);

        request.Host.Should().Be("[2001:db8::7]");
    }

    [Fact]
    public async Task The_highest_port_is_65535()
    {
        var request = await Socks5Wire.ReadRequestAsync(
            Stream(0x05, 0x01, 0x00, 0x01, 192, 0, 2, 7, 0xFF, 0xFF),
            CancellationToken.None);

        request.Port.Should().Be(65535);
    }

    [Fact]
    public async Task Bytes_after_a_request_stay_unread()
    {
        var stream = Stream(0x05, 0x01, 0x00, 0x01, 192, 0, 2, 7, 0x00, 0x50, 0xAA, 0xBB);

        await Socks5Wire.ReadRequestAsync(stream, CancellationToken.None);

        stream.Position.Should().Be(10);
    }

    [Fact]
    public async Task A_cancelled_token_cancels_the_read()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        var read = () => Socks5Wire.ReadRequestAsync(
            Stream(0x05, 0x01, 0x00, 0x01, 192, 0, 2, 7, 0x00, 0x50),
            source.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static MemoryStream Stream(params byte[] bytes) => new(bytes);

    private static MemoryStream Domain(byte command, string name, int port)
    {
        var bytes = Encoding.Latin1.GetBytes(name);
        return Stream([0x05, command, 0x00, 0x03, (byte)bytes.Length, .. bytes, (byte)(port >> 8), (byte)port]);
    }
}
