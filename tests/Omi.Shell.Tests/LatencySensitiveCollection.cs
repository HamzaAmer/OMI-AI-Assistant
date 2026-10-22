namespace Omi.Shell.Tests;

/// <summary>
/// Tests that assert a wall-clock budget (connect, ping, a local command, provider deadlines) or that run several real runtime
/// pieces at once. xUnit runs this collection on its own, after the parallel tests, so a budget measures OMI and not the other
/// test classes competing for the same CPU and thread pool. The budgets themselves are unchanged.
/// </summary>
[CollectionDefinition("LatencySensitive", DisableParallelization = true)]
public sealed class LatencySensitiveCollection;
