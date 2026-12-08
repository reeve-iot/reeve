using System;

namespace Reeve.Contracts.Validation;

/// <summary>Marks a string as INTENTIONALLY unbounded, satisfying the "every request string is
/// length-bounded" guard test. Purely declarative — use a real [MaxLength]/[StringLength] when a bound is meaningful.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class UnboundedTextAttribute(string reason) : Attribute
{
    /// <summary>Why this string is intentionally unbounded (shown in review; documents the exemption).</summary>
    public string Reason { get; } = reason;
}
