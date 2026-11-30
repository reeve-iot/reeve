using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Routing;

namespace Reeve.Api.Tests.Routing;

public sealed class ExpressionScopeHygieneFilterTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().AddOptions().BuildServiceProvider();

    private static DefaultHttpContext Post(Stream body, string contentType = "application/json")
    {
        var context = new DefaultHttpContext { RequestServices = Services };
        context.Request.Method = "POST";
        context.Request.ContentType = contentType;
        context.Request.Body = body;
        return context;
    }

    private static DefaultHttpContext Post(string json) => Post(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    private static async Task<(object? Answer, string? ReadByNext)> RunAsync(DefaultHttpContext http)
    {
        string? readByNext = null;
        var answer = await new ExpressionScopeHygieneFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(http),
            async _ =>
            {
                using var reader = new StreamReader(http.Request.Body, Encoding.UTF8, leaveOpen: true);
                readByNext = await reader.ReadToEndAsync();
                return "next";
            });
        return (answer, readByNext);
    }

    [Fact]
    public async Task A_clean_scope_reaches_the_library_with_its_body_still_readable()
    {
        const string json = "{\"expression\":\"expr:1+1\",\"contextScope\":\"global\"}";

        var (answer, read) = await RunAsync(Post(json));

        answer.Should().Be("next");
        read.Should().Be(json);
    }

    [Theory]
    [InlineData("{\"expression\":\"1\",\"contextScope\":\"workflow:\\u0000\"}")]
    [InlineData("{\"expression\":\"1\",\"ContextScope\":\"global\\u202e\"}")]
    [InlineData("{\"expression\":\"1\",\"contextScope\":\"global\\u200b\"}")]
    public async Task A_control_or_bidi_character_in_the_bound_scope_is_a_400(string json)
    {
        var (answer, read) = await RunAsync(Post(json));

        answer.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        read.Should().BeNull("the library never sees a refused body");
    }

    [Theory]
    [InlineData("{\"contextScope\":\"global\",\"ContextScope\":\"global\\u0007\"}")]
    [InlineData("{\"contextScope\":\"global\\u0007\",\"ContextScope\":\"global\"}")]
    [InlineData("{\"contextScope\":\"global\",\"contextScope\":\"global\"}")]
    public async Task Two_scope_keys_are_a_400_whichever_one_is_clean(string json)
    {
        var (answer, read) = await RunAsync(Post(json));

        answer.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        read.Should().BeNull();
    }

    [Fact]
    public async Task A_body_over_the_servers_limit_keeps_the_servers_413()
    {
        var (answer, read) = await RunAsync(Post(new ThrowingStream(new BadHttpRequestException("too large", StatusCodes.Status413PayloadTooLarge))));

        answer.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        read.Should().BeNull();
    }

    [Fact]
    public async Task A_body_that_cannot_be_read_is_left_to_the_library_to_refuse()
    {
        var reachedNext = false;
        var answer = await new ExpressionScopeHygieneFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(Post(new ThrowingStream(new IOException("the client went away")))),
            _ =>
            {
                reachedNext = true;
                return ValueTask.FromResult<object?>("next");
            });

        answer.Should().Be("next");
        reachedNext.Should().BeTrue();
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_left_to_the_library_to_refuse_and_stays_readable()
    {
        var (answer, read) = await RunAsync(Post("{\"contextScope\":"));

        answer.Should().Be("next");
        read.Should().Be("{\"contextScope\":");
    }

    [Fact]
    public async Task A_request_without_a_json_body_is_left_to_the_library()
    {
        var (answer, _) = await RunAsync(Post(new MemoryStream("x"u8.ToArray()), "text/plain"));

        answer.Should().Be("next");
    }

    private sealed class ThrowingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw failure;

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw failure;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
