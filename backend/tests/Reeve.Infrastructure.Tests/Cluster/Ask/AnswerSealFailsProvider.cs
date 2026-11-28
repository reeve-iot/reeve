using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.Tests.Cluster.Ask;

internal sealed class AnswerSealFailsProvider(IDataProtectionProvider inner) : IDataProtectionProvider
{
    public IDataProtector CreateProtector(string purpose) => new Protector(inner.CreateProtector(purpose), purpose);

    private sealed class Protector(IDataProtector inner, string purpose) : IDataProtector
    {
        public IDataProtector CreateProtector(string purpose1) => new Protector(inner.CreateProtector(purpose1), purpose1);

        public byte[] Protect(byte[] plaintext) =>
            purpose == "answer" ? throw new InvalidOperationException("secret-key-store-detail") : inner.Protect(plaintext);

        public byte[] Unprotect(byte[] protectedData) => inner.Unprotect(protectedData);
    }
}
