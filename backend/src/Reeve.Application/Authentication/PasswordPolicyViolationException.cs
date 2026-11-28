namespace Reeve.Application.Authentication;

public sealed class PasswordPolicyViolationException : Exception
{
    public PasswordPolicyViolationException(string message) : base(message)
    {
    }
}
