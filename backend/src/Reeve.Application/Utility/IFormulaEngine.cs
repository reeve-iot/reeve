namespace Reeve.Application.Utility;

public sealed record FormulaParseResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlySet<string> DetectedVariables);

public interface IFormulaEngine
{
    FormulaParseResult Parse(string expression);

    double Evaluate(string expression, IReadOnlyDictionary<string, double> variables);

    IReadOnlySet<string> ExtractVariables(string expression);
}
