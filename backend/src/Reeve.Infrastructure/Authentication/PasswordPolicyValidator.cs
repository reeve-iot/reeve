using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public sealed class PasswordPolicyValidator : IPasswordPolicyValidator
{
    public int MinLength { get; init; } = 8;

    public int MinCharacterCategories { get; init; } = 3;

    public void Validate(string password)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new PasswordPolicyViolationException("Password must not be empty or whitespace.");
        }

        if (password.Length < MinLength)
        {
            throw new PasswordPolicyViolationException(
                $"Password must be at least {MinLength} characters long.");
        }

        var categoriesPresent = CountCharacterCategories(password);
        if (categoriesPresent < MinCharacterCategories)
        {
            throw new PasswordPolicyViolationException(
                $"Password must contain characters from at least {MinCharacterCategories} of the following categories: " +
                "lowercase letters, uppercase letters, digits, and symbols (e.g. !@#$%).");
        }
    }

    private static int CountCharacterCategories(string password)
    {
        var hasLower = false;
        var hasUpper = false;
        var hasDigit = false;
        var hasSymbol = false;

        foreach (var ch in password)
        {
            if (char.IsLower(ch)) hasLower = true;
            else if (char.IsUpper(ch)) hasUpper = true;
            else if (char.IsDigit(ch)) hasDigit = true;
            else hasSymbol = true;

            if (hasLower && hasUpper && hasDigit && hasSymbol)
            {
                break;
            }
        }

        return (hasLower ? 1 : 0) + (hasUpper ? 1 : 0) + (hasDigit ? 1 : 0) + (hasSymbol ? 1 : 0);
    }
}
