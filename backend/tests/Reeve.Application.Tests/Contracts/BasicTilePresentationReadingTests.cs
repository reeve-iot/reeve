using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices;
using Xunit;

namespace Reeve.Application.Tests.Contracts;

public sealed class BasicTilePresentationReadingTests
{
    [Theory]
    [InlineData("""{"future":[1,2]}""")]
    [InlineData("""[1,[2,3],{"a":"b"}]""")]
    [InlineData("7")]
    [InlineData("null")]
    [InlineData("\"somethingNew\"")]
    public async Task An_unexpected_presentsAs_value_reads_as_auto_on_a_streamed_list(string value)
    {
        var list = $$"""[ {"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":{{value}}}, {"quickAction":"auto","stateLine":"auto","visibility":"auto","presentsAs":"outlet"} ]""";
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultBufferSize = 16 };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(list));

        var read = await JsonSerializer.DeserializeAsync<BasicTilePreferencesDto[]>(stream, web);

        read!.Select(p => p.PresentsAs).Should().Equal(BasicTilePresentation.Auto, BasicTilePresentation.Outlet);
    }
}
