using System.Collections;
using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts.Validation;

/// <summary>Caps the number of items in a collection; null is valid. Unlike <see cref="MaxLengthAttribute"/> it counts
/// without reflection, so a contract carrying it stays trim- and NativeAOT-safe.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter | AttributeTargets.Field, AllowMultiple = false)]
public sealed class MaxItemsAttribute : ValidationAttribute
{
    public MaxItemsAttribute(int count)
        : base("The field {0} must hold at most {1} items.")
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Count = count;
    }

    public int Count { get; }

    public override bool IsValid(object? value) => value switch
    {
        null => true,
        ICollection collection => collection.Count <= Count,
        IEnumerable items => items.Cast<object?>().Take(Count + 1).Count() <= Count,
        _ => false,
    };

    public override string FormatErrorMessage(string name) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessageString, name, Count);
}
