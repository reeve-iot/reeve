namespace Reeve.Application.Abstractions;

public interface IPasswordPolicyValidator
{
    void Validate(string password);
}
