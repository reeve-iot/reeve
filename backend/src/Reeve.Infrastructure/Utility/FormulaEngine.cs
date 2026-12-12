using Reeve.Application.Utility;

namespace Reeve.Infrastructure.Utility;

internal sealed class FormulaEngine : IFormulaEngine
{
    public const int MaxExpressionLength = 4096;

    public FormulaParseResult Parse(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression.Length > MaxExpressionLength)
            return new FormulaParseResult(false, ["Expression too long."], new HashSet<string>());

        var errors = new List<string>();
        var variables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var tokens = Lexer.Tokenize(expression);
            var parser = new Parser(tokens);
            var ast = parser.ParseExpression();
            parser.ExpectEnd();
            CollectVariables(ast, variables);
            return new FormulaParseResult(true, [], variables);
        }
        catch (FormulaParseException ex)
        {
            errors.Add(ex.Message);
            return new FormulaParseResult(false, errors, new HashSet<string>());
        }
    }

    public double Evaluate(string expression, IReadOnlyDictionary<string, double> variables)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression.Length > MaxExpressionLength)
            throw new FormulaEvaluationException("Expression too long.");

        AstNode ast;
        try
        {
            var tokens = Lexer.Tokenize(expression);
            var parser = new Parser(tokens);
            ast = parser.ParseExpression();
            parser.ExpectEnd();
        }
        catch (FormulaParseException ex)
        {
            throw new FormulaEvaluationException(ex.Message);
        }

        return Evaluator.Evaluate(ast, variables);
    }

    public IReadOnlySet<string> ExtractVariables(string expression)
    {
        var result = Parse(expression);
        if (!result.IsValid)
            throw new FormulaValidationException(string.Join("; ", result.Errors));
        return result.DetectedVariables;
    }

    private static void CollectVariables(AstNode node, HashSet<string> variables)
    {
        switch (node)
        {
            case VariableNode v:
                variables.Add(v.Name);
                break;
            case BinaryOpNode b:
                CollectVariables(b.Left, variables);
                CollectVariables(b.Right, variables);
                break;
            case UnaryMinusNode u:
                CollectVariables(u.Operand, variables);
                break;
            case FunctionCallNode f:
                foreach (var arg in f.Args)
                    CollectVariables(arg, variables);
                break;
        }
    }
}

internal sealed class FormulaParseException(string message) : Exception(message);

internal abstract class AstNode;
internal sealed class NumberNode(double value) : AstNode { public double Value { get; } = value; }
internal sealed class VariableNode(string name) : AstNode { public string Name { get; } = name; }
internal sealed class BinaryOpNode(char op, AstNode left, AstNode right) : AstNode
{
    public char Op { get; } = op;
    public AstNode Left { get; } = left;
    public AstNode Right { get; } = right;
}
internal sealed class UnaryMinusNode(AstNode operand) : AstNode { public AstNode Operand { get; } = operand; }
internal sealed class FunctionCallNode(string name, List<AstNode> args) : AstNode
{
    public string Name { get; } = name;
    public IReadOnlyList<AstNode> Args { get; } = args;
}

internal enum TokenKind { Number, Identifier, Plus, Minus, Star, Slash, LParen, RParen, Comma, End }

internal readonly struct Token(TokenKind kind, string text, double numericValue = 0)
{
    public TokenKind Kind { get; } = kind;
    public string Text { get; } = text;
    public double NumericValue { get; } = numericValue;
}

internal static class Lexer
{
    public const int MaxTokens = 2048;

    public static List<Token> Tokenize(string expression)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < expression.Length)
        {
            if (tokens.Count >= MaxTokens)
                throw new FormulaParseException("Too many tokens.");
            var ch = expression[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (IsNumberStart(expression, i, ch))
            {
                tokens.Add(ReadNumber(expression, ref i));
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                tokens.Add(ReadIdentifier(expression, ref i));
                continue;
            }
            tokens.Add(SymbolToken(ch, i));
            i++;
        }
        tokens.Add(new Token(TokenKind.End, string.Empty));
        return tokens;
    }

    private static bool IsNumberStart(string expression, int i, char ch) =>
        char.IsDigit(ch) || (ch == '.' && i + 1 < expression.Length && char.IsDigit(expression[i + 1]));

    private static Token ReadNumber(string expression, ref int i)
    {
        var start = i;
        while (i < expression.Length && (char.IsDigit(expression[i]) || expression[i] == '.')) i++;
        if (i < expression.Length && (expression[i] == 'e' || expression[i] == 'E'))
        {
            i++;
            if (i < expression.Length && (expression[i] == '+' || expression[i] == '-')) i++;
            while (i < expression.Length && char.IsDigit(expression[i])) i++;
        }
        var text = expression[start..i];
        if (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var val))
            throw new FormulaParseException($"Invalid number literal '{text}'.");
        return new Token(TokenKind.Number, text, val);
    }

    private static Token ReadIdentifier(string expression, ref int i)
    {
        var start = i;
        while (i < expression.Length && (char.IsLetterOrDigit(expression[i]) || expression[i] == '_')) i++;
        return new Token(TokenKind.Identifier, expression[start..i]);
    }

    private static Token SymbolToken(char ch, int i) =>
        ch switch
        {
            '+' => new Token(TokenKind.Plus, "+"),
            '-' => new Token(TokenKind.Minus, "-"),
            '*' => new Token(TokenKind.Star, "*"),
            '/' => new Token(TokenKind.Slash, "/"),
            '(' => new Token(TokenKind.LParen, "("),
            ')' => new Token(TokenKind.RParen, ")"),
            ',' => new Token(TokenKind.Comma, ","),
            _ => throw new FormulaParseException($"Unexpected character '{ch}' at position {i}.")
        };
}

internal sealed class Parser(List<Token> tokens)
{
    private const string NestingTooDeepMessage = "Expression nesting too deep.";

    public const int MaxRecursionDepth = 64;

    public const int MaxNodes = 512;
    private int _pos;
    private int _depth;
    private int _nodeCount;

    private void CountNode()
    {
        if (++_nodeCount > MaxNodes)
            throw new FormulaParseException("Expression is too complex.");
    }

    private Token Current => tokens[_pos];

    private Token Consume()
    {
        var t = tokens[_pos];
        _pos++;
        return t;
    }

    private void Expect(TokenKind kind)
    {
        if (Current.Kind != kind)
            throw new FormulaParseException($"Expected {kind} but got '{Current.Text}'.");
        Consume();
    }

    public void ExpectEnd()
    {
        if (Current.Kind != TokenKind.End)
            throw new FormulaParseException($"Unexpected token '{Current.Text}' after end of expression.");
    }

    public AstNode ParseExpression() => ParseAdditive();

    private AstNode ParseAdditive()
    {
        if (++_depth > MaxRecursionDepth) throw new FormulaParseException(NestingTooDeepMessage);
        try
        {
            var left = ParseMultiplicative();
            while (Current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                CountNode();
                var op = Consume().Kind == TokenKind.Plus ? '+' : '-';
                var right = ParseMultiplicative();
                left = new BinaryOpNode(op, left, right);
            }
            return left;
        }
        finally { _depth--; }
    }

    private AstNode ParseMultiplicative()
    {
        if (++_depth > MaxRecursionDepth) throw new FormulaParseException(NestingTooDeepMessage);
        try
        {
            var left = ParseUnary();
            while (Current.Kind is TokenKind.Star or TokenKind.Slash)
            {
                CountNode();
                var op = Consume().Kind == TokenKind.Star ? '*' : '/';
                var right = ParseUnary();
                left = new BinaryOpNode(op, left, right);
            }
            return left;
        }
        finally { _depth--; }
    }

    private AstNode ParseUnary()
    {
        if (++_depth > MaxRecursionDepth) throw new FormulaParseException(NestingTooDeepMessage);
        try
        {
            if (Current.Kind == TokenKind.Minus)
            {
                Consume();
                return new UnaryMinusNode(ParseUnary());
            }
            return ParsePrimary();
        }
        finally { _depth--; }
    }

    private AstNode ParsePrimary()
    {
        if (++_depth > MaxRecursionDepth) throw new FormulaParseException(NestingTooDeepMessage);
        try
        {
            if (Current.Kind == TokenKind.Number)
            {
                var t = Consume();
                return new NumberNode(t.NumericValue);
            }
            if (Current.Kind == TokenKind.Identifier)
            {
                var name = Consume().Text;
                if (Current.Kind == TokenKind.LParen)
                {
                    return ParseFunctionCall(name);
                }
                return new VariableNode(name);
            }
            if (Current.Kind == TokenKind.LParen)
            {
                Consume();
                var inner = ParseExpression();
                Expect(TokenKind.RParen);
                return inner;
            }
            throw new FormulaParseException($"Unexpected token '{Current.Text}' at position {_pos}.");
        }
        finally { _depth--; }
    }

    private AstNode ParseFunctionCall(string name)
    {
        Consume();
        var args = new List<AstNode>();
        if (Current.Kind != TokenKind.RParen)
        {
            args.Add(ParseExpression());
            while (Current.Kind == TokenKind.Comma)
            {
                Consume();
                args.Add(ParseExpression());
            }
        }
        Expect(TokenKind.RParen);
        if (!IsAllowedFunction(name))
            throw new FormulaParseException($"Function '{name}' is not allowed. Allowed functions: min, max, round, ceil, floor, abs.");

        ValidateFunctionArity(name, args.Count);
        return new FunctionCallNode(name, args);
    }

    private static void ValidateFunctionArity(string name, int argCount)
    {
        var lowerName = name.ToLowerInvariant();
        var expected = lowerName switch
        {
            "min" or "max" => 2,
            "round" or "ceil" or "floor" or "abs" => 1,
            _ => throw new FormulaParseException($"Function '{name}' is not allowed.")
        };

        if (argCount != expected)
            throw new FormulaParseException($"Function '{name}' expects {expected} arguments, but got {argCount}.");
    }

    private static bool IsAllowedFunction(string name) =>
        name.Equals("min", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("max", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("round", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ceil", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("floor", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("abs", StringComparison.OrdinalIgnoreCase);
}

internal static class Evaluator
{
    public static double Evaluate(AstNode node, IReadOnlyDictionary<string, double> variables)
    {
        return node switch
        {
            NumberNode n => n.Value,
            VariableNode v => ResolveVariable(v.Name, variables),
            UnaryMinusNode u => -Evaluate(u.Operand, variables),
            BinaryOpNode b => EvaluateBinary(b, variables),
            FunctionCallNode f => EvaluateFunction(f, variables),
            _ => throw new InvalidOperationException($"Unknown AST node type: {node.GetType().Name}")
        };
    }

    private static double ResolveVariable(string name, IReadOnlyDictionary<string, double> variables)
    {
        if (variables.TryGetValue(name, out var value))
            return value;
        throw new FormulaEvaluationException($"Variable '{name}' is not defined.");
    }

    private static double EvaluateBinary(BinaryOpNode node, IReadOnlyDictionary<string, double> variables)
    {
        var left = Evaluate(node.Left, variables);
        var right = Evaluate(node.Right, variables);
        return node.Op switch
        {
            '+' => left + right,
            '-' => left - right,
            '*' => left * right,
            '/' => right == 0.0 ? double.NaN : left / right,
            _ => throw new InvalidOperationException($"Unknown operator '{node.Op}'.")
        };
    }

    private static double EvaluateFunction(FunctionCallNode node, IReadOnlyDictionary<string, double> variables)
    {
        var name = node.Name.ToLowerInvariant();
        return name switch
        {
            "min" => Math.Min(Evaluate(node.Args[0], variables), Evaluate(node.Args[1], variables)),
            "max" => Math.Max(Evaluate(node.Args[0], variables), Evaluate(node.Args[1], variables)),
            "round" => Math.Round(Evaluate(node.Args[0], variables), MidpointRounding.AwayFromZero),
            "ceil" => Math.Ceiling(Evaluate(node.Args[0], variables)),
            "floor" => Math.Floor(Evaluate(node.Args[0], variables)),
            "abs" => Math.Abs(Evaluate(node.Args[0], variables)),
            _ => throw new FormulaEvaluationException($"Function '{node.Name}' is not allowed.")
        };
    }
}
