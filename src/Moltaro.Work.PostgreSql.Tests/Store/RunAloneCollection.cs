namespace Moltaro.Work.PostgreSql.Tests.Store;

// The test classes that run alone: after the parallel collections of the assembly, one at a time, with no other case of
// the assembly beside them. Their cases bound a statement by wall-clock time; cases running beside them on the same
// server would make that bound measure their load instead of the statement's plan. Public, as xUnit requires of a
// collection definition.
[CollectionDefinition(DisableParallelization = true)]
public sealed class RunAloneCollection;
