using System;
using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts.Validation;

/// <summary>Rejects control characters (incl. the NUL byte PostgreSQL cannot store in text columns) and
/// invisible/bidi formatting characters. Null/empty is valid, so this composes with <c>Required</c>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter | AttributeTargets.Field, AllowMultiple = false)]
public sealed class NoControlCharactersAttribute : ValidationAttribute
{
    /// <summary>When true, permits \n, \r and \t for multi-line free text while still rejecting NUL and
    /// every other control/format character.</summary>
    public bool AllowLineBreaks { get; set; }

    public override bool IsValid(object? value)
    {
        if (value is not string s || s.Length == 0)
        {
            return true;
        }

        foreach (var c in s)
        {
            if (char.IsControl(c))
            {
                if (AllowLineBreaks && (c == '\n' || c == '\r' || c == '\t'))
                {
                    continue;
                }

                return false;
            }

            if (IsInvisibleOrBidiFormatChar(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsInvisibleOrBidiFormatChar(char c)
    {
        int code = c;
        return code switch
        {
            0x200B => true,
            0x200C => true,
            0x200D => true,
            0x200E => true,
            0x200F => true,
            0x202A => true,
            0x202B => true,
            0x202C => true,
            0x202D => true,
            0x202E => true,
            0x2066 => true,
            0x2067 => true,
            0x2068 => true,
            0x2069 => true,
            0xFEFF => true,
            _ => false,
        };
    }

    public override string FormatErrorMessage(string name) =>
        $"The {name} field must not contain control or invisible/bidirectional formatting characters.";
}
