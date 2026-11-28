namespace Reeve.Application.Abstractions;

public interface IKnownSecretRegistry
{
    void Register(string? value);
    void Register(string sourceKey, string? value);
    string Mask(string value);
}
