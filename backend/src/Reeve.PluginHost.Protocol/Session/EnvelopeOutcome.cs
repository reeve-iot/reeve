namespace Reeve.PluginHost.Protocol.Session;

public abstract record EnvelopeOutcome
{
    private EnvelopeOutcome()
    {
    }

    public sealed record Ok(ReadOnlyMemory<byte> Payload) : EnvelopeOutcome;

    public sealed record Failed(string Code, string Message, IReadOnlyDictionary<string, string> Data) : EnvelopeOutcome
    {
        private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

        public static Failed Of(string code, string message) => new(PoolCallLimits.CutCode(code), PoolCallLimits.CutMessage(message), NoData);

        public static Failed Of(PoolCallException exception) =>
            new(PoolCallLimits.CutCode(exception.Code), PoolCallLimits.CutMessage(exception.Message), PoolCallLimits.CutData(exception.Data) ?? NoData);

        public PoolCallException ToException() => PoolCallException.Cut(Code, Message, Data);
    }
}
