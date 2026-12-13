namespace Reeve.Contracts.Validation;

/// <summary>Names the <c>errorCode</c> a 400 model-validation response carries when this member fails validation.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false)]
public sealed class ValidationErrorCodeAttribute(string code) : Attribute
{
    public string Code { get; } = code;
}
