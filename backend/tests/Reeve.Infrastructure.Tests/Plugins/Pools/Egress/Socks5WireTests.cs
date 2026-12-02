using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class Socks5WireTests
{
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
        credentials.Password.Should().BeEmpty();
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
            .WithMessage("The client sent a host name with a byte outside printable ASCII.");
    }

    [Fact]
    public async Task A_name_with_a_byte_above_ASCII_is_a_protocol_error()
    {
        var stream = Stream(0x05, 0x01, 0x00, 0x03, 0x02, 0xC3, 0xA9, 0x01, 0xBB);

        var read = () => Socks5Wire.ReadRequestAsync(stream, CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client sent a host name with a byte outside printable ASCII.");
    }

    [Fact]
    public async Task A_name_with_the_delete_byte_is_a_protocol_error()
    {
        var read = () => Socks5Wire.ReadRequestAsync(Domain(0x01, "first\u007F.invalid", 443), CancellationToken.None);

        (await read.Should().ThrowAsync<Socks5ProtocolException>())
            .WithMessage("The client sent a host name with a byte outside printable ASCII.");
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
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Each_reply_is_ten_bytes_with_its_code(byte code)
    {
        using var output = new MemoryStream();

        await Socks5Wire.WriteReplyAsync(output, (Socks5Reply)code, CancellationToken.None);

        output.ToArray().Should().Equal(0x05, code, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00);
    }

    private static MemoryStream Stream(params byte[] bytes) => new(bytes);

    private static MemoryStream Domain(byte command, string name, int port)
    {
        var bytes = Encoding.Latin1.GetBytes(name);
        return Stream([0x05, command, 0x00, 0x03, (byte)bytes.Length, .. bytes, (byte)(port >> 8), (byte)port]);
    }
}
