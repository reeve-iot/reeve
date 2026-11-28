namespace ContractsCodegen.Tests.Fixtures.Clash;

public sealed record Leaf(int Other);

public sealed record UsesBothLeaves(Fixtures.Leaf First, Leaf Second);
