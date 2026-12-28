using Tia.Core.Model;
using Tia.Workspace;
using Tia.Workspace.Harness;

namespace Tia.Integration.Tests;

/// <summary>
/// The graph is built from what the source says, and the compiler does a good deal it does not say:
/// the constructor an initializer runs in, the <c>Length</c> behind <c>^1</c>, the base constructor
/// an empty constructor calls. The IL lists every one, so this asks of each call into the fixtures'
/// own source whether the graph lets a change to the callee reach the caller.
/// </summary>
[Collection(nameof(FixtureCollection))]
public sealed class IlOracleTests(XunitFixtureRepository repository)
{
    [Fact]
    public async Task Every_call_the_compiler_emitted_into_the_fixtures_reaches_its_caller()
    {
        var solution = await SolutionGraph.LoadAsync(
            repository.AnalysisRoot, repository.SolutionPath, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(solution.Problems);

        var result = IlOracle.Check(solution, cancellationToken: TestContext.Current.CancellationToken);

        // Checked is asserted so that an oracle that read nothing cannot pass.
        Assert.True(result.Checked > 20, IlOracle.Render(result));
        Assert.True(result.Missing.Count == 0, IlOracle.Render(result));
    }

    [Fact]
    public async Task The_oracle_reports_a_call_whose_edge_is_gone()
    {
        var solution = await SolutionGraph.LoadAsync(
            repository.AnalysisRoot, repository.SolutionPath, cancellationToken: TestContext.Current.CancellationToken);

        // Every node and no edge: each call into the fixtures' source is then unreached, which is
        // what an engine that lost an edge looks like to the oracle.
        var stripped = new ImpactGraph();
        foreach (var node in solution.Graph.Nodes.Values)
        {
            stripped.AddNode(node);
        }

        var result = IlOracle.Check(solution, stripped, TestContext.Current.CancellationToken);

        Assert.NotEmpty(result.Missing);
    }
}
