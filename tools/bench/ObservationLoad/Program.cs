using System.Text.Json;
using Reeve.ObservationLoad;

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};

try
{
    var parsed = BenchArgs.Parse(Environment.GetCommandLineArgs()[1..]);
    var report = parsed.Role switch
    {
        "writer" => await WriterRole.RunAsync(parsed, stopping.Token),
        "reader" => await ReaderRole.RunAsync(parsed, stopping.Token),
        _ => throw new ArgumentException($"Unknown --role '{parsed.Role}'; expected writer or reader."),
    };
    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    return 0;
}
catch (ArgumentException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    await Console.Error.WriteLineAsync(
        "usage: Reeve.ObservationLoad --role writer|reader --redis host:port [--seconds N] [--instances N] " +
        "[--rate N] [--size N] [--poll-ms N] [--lag-ms N] [--consumer-delay-ms N] [--dispatch-ms N] [--open-timeout-s N] " +
        "[--drain-timeout-s N] [--checkpoint-bytes N] [--checkpoint-seconds N] [--options <json>] [--id-file <path>]");
    return 2;
}
catch (Exception ex)
{
    await Console.Error.WriteLineAsync(ex.ToString());
    return 1;
}
