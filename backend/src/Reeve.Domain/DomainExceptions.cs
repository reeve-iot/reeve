using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Reeve.Infrastructure.IntegrationTests")]

namespace Reeve.Domain;

public class DomainException : Exception
{
    public DomainException(string message) : base(message)
    {
    }

    public DomainException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
