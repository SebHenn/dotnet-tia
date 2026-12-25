using Tia.Core.Reporting;
using Tia.Workspace;

namespace Tia.Integration.Tests;

/// <summary>
/// A sequence of edits, each analysed three ways, which must keep giving the same answer.
/// </summary>
/// <remarks>
/// The cache, the resident workspace and the batched diff are shortcuts, and a shortcut that
/// drifts does not fail: it selects too little. The tests beside this one check a single edit.
/// State that is wrong only after the third or the tenth edit - a cache entry that outlives the
/// file it described, a document the refresh did not rebind, a rename the diff paired badly - needs
/// a run of them. Edits are drawn from a seed, and a difference names the seed and the step so
/// the run can be repeated. <c>TIA_EDIT_SEQUENCE_STEPS</c> and <c>TIA_EDIT_SEQUENCE_SEED</c> widen it
/// for a nightly job.
/// </remarks>
[Collection(nameof(FixtureCollection))]
public sealed class EditSequenceTests(XunitFixtureRepository repository) : IDisposable
{
    private const int DefaultSteps = 8;

    private const int DefaultSeed = 20261225;

    private const string Core = "Fixtures.Core/";

    /// <summary>
    /// Each edit is a pair of texts for one file; applying it swaps whichever side is present for
    /// the other, so the same edit can come up again and undo itself.
    /// </summary>
    private static readonly (string File, string A, string B)[] Toggles =
    [
        (Core + "Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;"),
        (Core + "Calculator.cs", "public int Subtract(int a, int b) => a - b;", "public int Subtract(int a, int b, int c = 0) => a - b - c;"),
        (Core + "Limits.cs", "MaxRetries = 3;", "MaxRetries = 4;"),
        (Core + "Greeting.cs", "$\"Hello, {name}\"", "$\"Hi, {name}\""),
        (Core + "Greeting.cs", "greeter.Greet(name) + \"!\"", "greeter.Greet(name) + \"?\""),
        (Core + "Box.cs", "public T? Take() => _value;", "public T? Take() => _value;\n\n    public bool Holds() => _value is not null;"),
        (Core + "Counter.cs", "public int Increment() => ++_value;", "public int Increment() => _value += 1;"),
        (Core + "Splitter.Part2.cs", "parts[^1]", "parts[parts.Length - 1]"),
        (Core + "Fixtures.Core.csproj", "<RootNamespace>Fixtures.Core</RootNamespace>", "<RootNamespace>Fixtures.Core</RootNamespace>\n    <NoWarn>$(NoWarn);CS1591</NoWarn>"),
    ];

    public void Dispose() => repository.Revert();

    [Fact]
    public async Task A_cold_run_a_warm_cache_and_a_resident_workspace_agree_after_every_edit()
    {
        var steps = Setting("TIA_EDIT_SEQUENCE_STEPS", DefaultSteps);
        var seed = Setting("TIA_EDIT_SEQUENCE_SEED", DefaultSeed);
        var random = new Random(seed);
        var history = new List<string>();
        var added = 0;

        using var resident = await ResidentWorkspace.OpenAsync(
            repository.SolutionPath, repository.AnalysisRoot, cancellationToken: TestContext.Current.CancellationToken);

        for (var step = 1; step <= steps; step++)
        {
            var reopen = false;

            // One in five adds a test file, which a refresh cannot learn about and which must be
            // selected because it is new; the rest swap one of the texts above.
            if (random.Next(5) == 0)
            {
                added++;
                var name = $"Fixtures.Tests/Added{added}Tests.cs";
                repository.Write(name, $"using Fixtures.Core;\nusing Xunit;\n\nnamespace Fixtures.Tests;\n\npublic class Added{added}Tests\n{{\n    [Fact]\n    public void Adds() => Assert.Equal(3, new Calculator().Add(1, 2));\n}}\n");
                history.Add($"add {name}");
                reopen = true;
            }
            else
            {
                var (file, a, b) = Toggles[random.Next(Toggles.Length)];
                var path = repository.PathOf(file.Split('/'));
                var swapped = File.ReadAllText(path).Contains(a, StringComparison.Ordinal);
                repository.Edit(file, swapped ? a : b, swapped ? b : a);
                history.Add($"{(swapped ? "A>B" : "B>A")} {file} {a[..Math.Min(a.Length, 30)]}");
                reopen = ResidentWorkspace.NeedsReopen(file);
            }

            if (reopen)
            {
                await resident.ReopenAsync(cancellationToken: TestContext.Current.CancellationToken);
            }

            var cold = await repository.AnalyzeAsync(useCache: false);
            var warm = await repository.AnalyzeAsync(useCache: true);
            var served = await AnalyseResidentAsync(resident);

            var context = $"seed {seed}, step {step}: {string.Join(" | ", history)}";
            Assert.True(Answer(cold) == Answer(warm), $"the warm cache differs from a cold run. {context}\ncold: {Answer(cold)}\nwarm: {Answer(warm)}");
            Assert.True(Answer(cold) == Answer(served), $"the resident workspace differs from a cold run. {context}\ncold: {Answer(cold)}\nresident: {Answer(served)}");
        }
    }

    private static int Setting(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

    /// <summary>What the analysis tells a caller to run, in a form that compares as text.</summary>
    private static string Answer(AnalysisReport report) =>
        (report.IsFullRun ? "FULL; " : string.Empty) +
        string.Join("; ", report.Projects.OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"{p.Name}={p.SelectedTests}[{string.Join(",", p.Tests.Order(StringComparer.Ordinal))}]"));

    private async Task<AnalysisReport> AnalyseResidentAsync(ResidentWorkspace resident)
    {
        var outcome = await new SolutionAnalyzer(
            new AnalysisOptions
            {
                RepositoryRoot = repository.AnalysisRoot,
                BaseRef = "HEAD",
                SolutionPath = repository.SolutionPath,
                UseCache = false,
                FallbackFullOnError = false,
            },
            (clock, token) => Task.FromResult(resident.Refresh(clock, token).Workspace))
            .AnalyzeAsync(TestContext.Current.CancellationToken);

        return outcome.Report;
    }
}
