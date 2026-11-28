using System.Globalization;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Reeve.Application.Abstractions;

namespace Reeve.Api.Logging;

public sealed class KnownSecretMaskingSink(Serilog.ILogger sinks, IKnownSecretRegistry registry) : ILogEventSink, IDisposable
{
    public void Emit(LogEvent logEvent)
    {
        var rendered = logEvent.MessageTemplate.Render(logEvent.Properties, CultureInfo.InvariantCulture);
        var maskedMessage = registry.Mask(rendered);
        var changed = !ReferenceEquals(rendered, maskedMessage) && !StringComparer.Ordinal.Equals(rendered, maskedMessage);
        if (!changed && (logEvent.Exception is null || logEvent.Exception.ToString() == registry.Mask(logEvent.Exception.ToString()))
                     && logEvent.Properties.Values.All(value => ReferenceEquals(value, MaskValue(value))))
        {
            sinks.Write(logEvent);
            return;
        }
        var properties = logEvent.Properties
            .Select(pair => new LogEventProperty(pair.Key, MaskValue(pair.Value)))
            .ToArray();
        var exceptionText = logEvent.Exception?.ToString();
        var maskedExceptionText = exceptionText is null ? null : registry.Mask(exceptionText);
        var exception = maskedExceptionText is not null && maskedExceptionText != exceptionText
            ? new MaskedSecretException(logEvent.Exception!.GetType().FullName ?? logEvent.Exception.GetType().Name, maskedExceptionText)
            : logEvent.Exception;
        var maskedPropertyMap = properties.ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        var maskedRendered = logEvent.MessageTemplate.Render(maskedPropertyMap, CultureInfo.InvariantCulture);
        var template = maskedMessage == maskedRendered
            ? logEvent.MessageTemplate
            : new MessageTemplate(maskedMessage, [new TextToken(maskedMessage)]);
        var masked = new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            exception,
            template,
            properties,
            logEvent.TraceId ?? default,
            logEvent.SpanId ?? default);
        sinks.Write(masked);
    }

    public void Dispose()
    {
        if (sinks is IDisposable disposable)
            disposable.Dispose();
    }

    private LogEventPropertyValue MaskValue(LogEventPropertyValue value) => value switch
    {
        ScalarValue { Value: string text } scalar => MaskScalar(scalar, text),
        ScalarValue { Value: { } scalar } nonStringScalar => MaskRenderedScalar(nonStringScalar, scalar),
        SequenceValue sequence => MaskSequence(sequence),
        StructureValue structure => MaskStructure(structure),
        DictionaryValue dictionary => MaskDictionary(dictionary),
        _ => value
    };

    private LogEventPropertyValue MaskScalar(ScalarValue original, string text)
    {
        var masked = registry.Mask(text);
        return ReferenceEquals(masked, text) || masked == text ? original : new ScalarValue(masked);
    }

    private LogEventPropertyValue MaskRenderedScalar(ScalarValue original, object value)
    {
        if (value.GetType().IsPrimitive || value is decimal)
            return original;
        var rendered = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (rendered is null)
            return original;
        var masked = registry.Mask(rendered);
        return masked == rendered ? original : new ScalarValue(masked);
    }

    private LogEventPropertyValue MaskSequence(SequenceValue sequence)
    {
        var elements = sequence.Elements.Select(MaskValue).ToArray();
        return elements.Where((element, index) => !ReferenceEquals(element, sequence.Elements[index])).Any()
            ? new SequenceValue(elements)
            : sequence;
    }

    private LogEventPropertyValue MaskStructure(StructureValue structure)
    {
        var properties = structure.Properties.Select(property => new LogEventProperty(property.Name, MaskValue(property.Value))).ToArray();
        return properties.Where((property, index) => !ReferenceEquals(property.Value, structure.Properties[index].Value)).Any()
            ? new StructureValue(properties, structure.TypeTag)
            : structure;
    }

    private LogEventPropertyValue MaskDictionary(DictionaryValue dictionary)
    {
        var original = dictionary.Elements.ToArray();
        var elements = dictionary.Elements.Select(pair => new KeyValuePair<ScalarValue, LogEventPropertyValue>(
            (ScalarValue)MaskValue(pair.Key), MaskValue(pair.Value))).ToArray();
        var changed = elements.Where((pair, index) =>
            !ReferenceEquals(pair.Key, original[index].Key) || !ReferenceEquals(pair.Value, original[index].Value)).Any();
        return changed ? new DictionaryValue(elements) : dictionary;
    }

    private sealed class MaskedSecretException(string originalType, string maskedText) : Exception(maskedText)
    {
        public override string ToString() => maskedText.StartsWith(originalType + ":", StringComparison.Ordinal)
            ? maskedText
            : $"{originalType}: {maskedText}";
    }
}
