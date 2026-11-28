namespace Reeve.Domain.Entities;

public enum RepositoryProviderKind
{
    GitHub = 0,
    GitLab = 1,
    Oci = 2,
}

public enum RepositoryStrategy
{
    Release = 0,
    Tag = 1,
    Branch = 2,
}

public enum RepositorySourceKind
{
    SingleRepo = 0,
    Index = 1,
}
