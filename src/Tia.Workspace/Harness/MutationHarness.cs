using System.Diagnostics;
using Tia.Core.Caching;
using Tia.Core.Infrastructure;
using Tia.Core.Model;
using Tia.Core.Reporting;
using Tia.Core.Validation;
using Tia.Frameworks;

namespace Tia.Workspace.Harness;

/// <summary>
/// Mutation-based correctness checking.
/// </summary>
/// <remarks>
/// Real commits are almost all green, so replaying history yields very few failing tests to check
/// a selection against. Injected mutations produce unlimited ground truth instead: mutate a
/// method, select against that mutation as the diff, then run the whole suite. Any test that
/// fails but was not selected is a miss. The oracle is exact and the pass criterion is
/// unambiguous, which is what makes zero misses usable as a merge gate.
/// </remarks>
/// <param name="notice">
/// Where to say that the harness changed the working tree on its own account - putting back a
/// mutation a killed run left behind. Separate from <paramref name="log"/>, which <c>--json</c>
/// silences, because a file rewritten without a word is not something to keep quiet about.
/// Defaults to the log.
/// </param>
public sealed class MutationHarness(AnalysisOptions options, Action<string>? log = null, Action<string>? notice = null)
{
    private readonly Action<string> _log = log ?? (_ => { });
    private readonly Action<string> _notice = notice ?? log ?? (_ => { });
    private DotnetTestMode _testMode;

    /// <summary>
    /// Whether a test that failed under a mutation was in the selection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This single comparison is what "zero misses" means, so it is worth being exact about. It
    /// used to be a *symmetric suffix* match - <c>failing.EndsWith(selected) ||
    /// selected.EndsWith(failing)</c> - which was a workaround for TRX reporting bare method names
    /// for NUnit. That is fixed at the source now: <see cref="TrxParser"/> qualifies every result
    /// from its test definition.
    /// </para>
    /// <para>
    /// The workaround outlived its cause and was dangerous on its own terms: a failing
    /// <c>Foo.CounterTests.Increments</c> matched a selected <c>Bar.OtherTests.Increments</c> and
    /// the sample was recorded Clean. A gate whose comparison is loose reports PASS for misses,
    /// which is the one failure mode that makes every number it produces worthless.
    /// </para>
    /// <para>
    /// Both sides are normalised: a parameterised test is selected whole, so the selection holds
    /// <c>Ns.Cls.Method</c> while the runner reports <c>Ns.Cls.Method(1, "a")</c>.
    /// </para>
    /// </remarks>
    public static bool IsSelected(string failingTest, IReadOnlySet<string> selected) =>
        selected.Contains(TrxParser.NormalizeTestName(failingTest)) ||
        selected.Contains(failingTest);

    /// <summary>
    /// The one-based position of the earliest failing test in the ordered selection, or zero when
    /// no failing test appears in it.
    /// </summary>
    /// <remarks>
    /// Zero for "no failing test is in the order" rather than for "nothing failed", and the two
    /// are not the same thing: a sample whose failures were all missed has failures and no
    /// position. Both are excluded from the average, because neither says anything about how well
    /// the order works - the first had nothing to find and the second is a miss, which is a
    /// different and worse problem already counted elsewhere.
    /// </remarks>
    public static int FirstFailureAt(IReadOnlyList<string> ordered, IReadOnlyList<(string Project, string Test)> failures)
    {
        var failing = new HashSet<string>(failures.Select(f => TrxParser.NormalizeTestName(f.Test)), StringComparer.Ordinal);
        if (failing.Count == 0)
        {
            return 0;
        }

        for (var position = 0; position < ordered.Count; position++)
        {
            if (failing.Contains(ordered[position]) || failing.Contains(TrxParser.NormalizeTestName(ordered[position])))
            {
                return position + 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// Refuses to run against a working tree that already has modifications.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every sample diffs the working tree against <c>HEAD</c>, so a tracked file that was already
    /// modified is in *every* sample's diff alongside the injected mutation. The selection grows to
    /// cover it, and a gate whose selection is drifting toward everything cannot find a miss - it
    /// reports PASS either way. That is exactly how the byte-order-mark defect stayed invisible,
    /// and an uncommitted edit reproduces it deliberately.
    /// </para>
    /// <para>
    /// The second reason is the working tree itself. The harness restores what it mutated, but a
    /// run killed between the write and the restore leaves a mutated file behind - and against a
    /// dirty tree there is no way for anyone, including the harness, to tell that leftover from
    /// work in progress. The replay harness has refused to start on a dirty tree since it was
    /// written; the asymmetry was never intentional.
    /// </para>
    /// <para>
    /// Untracked files count here, which is where this differs from the replay harness. Replay
    /// excludes them because a checkout leaves them alone; the mutation harness has no checkout,
    /// and <see cref="Tia.Core.Diff.DiffResolver"/> deliberately adds untracked files to the diff
    /// so that a newly written test is not invisible. So an untracked file inflates a sample's
    /// selection exactly as a modified one does. Ignored paths - build output, the <c>.tia</c>
    /// cache this very run writes - are not reported by <c>git status</c> and do not count.
    /// </para>
    /// <para>
    /// A <c>git status</c> that fails is a refusal too (#38). It used to return early, so a check
    /// whose whole purpose is to stop the harness mutating a tree it cannot account for let it do
    /// exactly that whenever git could not say what the tree held - a corrupt index, a lock held
    /// by another process, a directory git does not recognise.
    /// </para>
    /// </remarks>
    /// <param name="cacheDirectory">
    /// Left out like <c>.tia/</c>, which git ignores: a custom <c>--cache-dir</c> that it does not
    /// ignore would otherwise make every tree this harness has itself run in look dirty (#44).
    /// </param>
    internal static void RequireCleanWorkingTree(string repositoryRoot, string? cacheDirectory = null)
    {
        var excluded = CacheDirectory.RelativeTo(repositoryRoot, repositoryRoot, cacheDirectory ?? ".tia");
        var status = ProcessRunner.Run(
            "git",
            excluded is null ? ["status", "--porcelain"] : ["status", "--porcelain", "--", ":/", $":(exclude,literal){excluded}"],
            repositoryRoot);

        if (!status.Succeeded)
        {
            throw new UnverifiableWorkingTreeException(
                $"`git status` failed in {repositoryRoot} (exit {status.ExitCode}), so the harness cannot tell " +
                "whether the working tree is clean, and it mutates that tree in place: " +
                status.StandardError.Trim());
        }

        if (status.StandardOutput.Trim().Length == 0)
        {
            return;
        }

        var modified = status.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Take(5)
            .ToList();

        throw new InvalidOperationException(
            "the working tree is not clean, and the harness mutates it in place. Every sample " +
            "diffs the working tree against HEAD, so these changes would be analysed alongside " +
            "each injected mutation: the selection would grow to cover them and a miss could no " +
            "longer be detected. Commit or stash them first. Changed: " +
            string.Join(", ", modified) + (modified.Count == 5 ? ", ..." : string.Empty));
    }

    /// <param name="allowProjectGranularity">
    /// Opt in to gating a repository whose test projects cannot write TRX. The harness then reads
    /// each project's exit code instead of its individual outcomes, which can prove a miss and
    /// never a pass. Off by default: a weaker gate that looked like the real one would put a clean
    /// verdict on a run that could not see what it claimed to check.
    /// </param>
    public async Task<MutationHarnessResult> RunAsync(
        int sampleCount,
        Random random,
        bool allowProjectGranularity = false,
        CancellationToken cancellationToken = default)
    {
        // First, so that a mutation a killed run left behind is put back rather than reported as a
        // dirty tree - whose advice is to commit it.
        if (MutationSentinel.Recover(options.RepositoryRoot, options.CacheDirectory) is { } recovered)
        {
            _notice(recovered);
        }

        RequireCleanWorkingTree(options.RepositoryRoot, options.CacheDirectory);

        // The mutation lives in the working tree, so HEAD is the base by construction.
        var analysisOptions = options with { BaseRef = "HEAD", DefaultBranch = null, ForceFull = false };

        var survey = await new SolutionAnalyzer(analysisOptions with { ForceFull = true })
            .AnalyzeAsync(cancellationToken).ConfigureAwait(false);

        // Before the count below, which a failed load satisfies: the test projects are all there,
        // they simply hold nothing. Every sample would then mutate, run a suite of no tests, find
        // no failure and report a clean check - twenty-five confirmations that nothing was missed
        // out of a set with nothing in it.
        if (survey.Report.WorkspaceUnusable)
        {
            throw new InvalidOperationException(
                "the workspace did not resolve, so there is no suite to gate: " +
                string.Join("; ", survey.Report.LoadFailures));
        }

        if (survey.Report.Projects.Count == 0)
        {
            // Analysis falls back to a full run rather than throwing, so a solution that could not
            // be opened at all arrives here looking exactly like one with no tests in it. Carrying
            // the reason through turns "no test projects were found" - which sent one debugging
            // session after the wrong problem - back into "solution file not found".
            var reasons = survey.Report.FullRunReasons.Count > 0
                ? " (" + string.Join("; ", survey.Report.FullRunReasons) + ")"
                : string.Empty;

            throw new InvalidOperationException($"no test projects were found in this solution{reasons}");
        }

        var (candidates, unreferenced) = CollectCandidates(survey.Projects);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("no production source files were found to mutate");
        }

        candidates = [.. candidates, .. CollectContentCandidates(options.RepositoryRoot, options.SolutionPath, survey.Projects)];

        var engine = new MutationEngine();
        var space = SiteSpace(candidates, engine, random);
        if (space.Count == 0)
        {
            throw new InvalidOperationException($"none of the {candidates.Count} candidate file(s) offers a mutation site");
        }

        _log($"{candidates.Count} candidate file(s) with {space.Count} mutation site(s), {survey.AllTests.Count} test(s), {sampleCount} sample(s)");

        // Named, because leaving a project out is a decision about what the gate covers. A
        // benchmark or sample project no test references gives a mutation nothing that could
        // fail: on NodaTime, 7 of 25 samples landed there and each cost about 100 s of suite.
        if (unreferenced.Count > 0)
        {
            _log($"not mutated, because no test project references them: {string.Join(", ", unreferenced)}");
        }

        // One baseline run, before any mutation, to find out whether outcomes can be read at all.
        // Without it that answer arrives once per sample as "inconclusive", so a 60-sample run
        // spends an hour discovering something a single run could have said up front - and ends
        // with a verdict that proves nothing, which is easy to mistake for a verdict that passed.
        _testMode = GlobalJson.ReadTestMode(options.RepositoryRoot);
        var baselineStarted = Stopwatch.GetTimestamp();
        var preflight = RunFullSuite(survey.Report.Projects, _testMode, timeout: null, heapLimit: null, cancellationToken);
        var baseline = Stopwatch.GetElapsedTime(baselineStarted);
        var budget = Budget(baseline);
        var heapLimit = HeapLimit(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        _log($"baseline suite took {baseline.TotalSeconds:0}s; " +
             $"each mutated run is capped at {budget.TotalSeconds:0}s per project and " +
             (Environment.GetEnvironmentVariable(SuiteRunner.HeapLimitVariable) is { Length: > 0 } inherited
                 ? $"{SuiteRunner.HeapLimitVariable}={inherited} per process, as set"
                 : $"{SuiteRunner.FormatBytes(heapLimit)} of heap per process"));

        var projectGranularity = false;

        // A baseline whose test host dies is not one to compare mutations against, and the
        // project-exit-code fallback cannot help: the tests after the crash never ran, mutated or not.
        if (preflight.Crashed.Count > 0)
        {
            throw new InvalidOperationException(
                "The baseline run, before any mutation, is not trustworthy: " +
                preflight.DescribeUnobserved("the harness needs a TRX reporter to read outcomes") +
                ". Fix or exclude what crashes it, then run again.");
        }

        if (preflight.Unobserved.Count > 0)
        {
            if (!allowProjectGranularity)
            {
                throw new InvalidOperationException(UnobservableMessage(preflight.Unobserved, survey.Report.Projects));
            }

            projectGranularity = true;
            _log($"outcomes are unreadable for {string.Join(", ", preflight.Unobserved)}; " +
                 "falling back to each project's exit code, which can find a miss but never rule one out");
        }

        var samples = new List<MutationSample>();

        // Analyses against a mutated tree read the survey's cache and write nothing back (#39).
        var sampleOptions = analysisOptions with { WriteCache = false };

        // Every sample assumes the working tree it starts from is the one the last sample handed
        // back. When that stopped being true - a stripped byte-order mark that never went back on
        // - the diff grew with every sample and so did the selection, and a gate that selects more
        // and more cannot find a miss. Nothing in the output said so, so the harness now checks.
        var before = Fingerprint(candidates);

        // Drawn without replacement from a shuffle of every site (#39). Drawing a file and then a
        // site in it, with replacement, ran 47 mutated samples covering about 14 distinct
        // mutations on the fixture gate - one of them six times - and spent a skip on every
        // file that turned out to have no site at all.
        var next = 0;
        for (var index = 1; index <= sampleCount;)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (next == space.Count)
            {
                _log($"site space exhausted after {index - 1} distinct mutation(s); {sampleCount - index + 1} sample(s) not run");
                break;
            }

            // A site that offers nothing on closer inspection - a hexadecimal literal - is passed
            // over without spending a sample on it.
            if (await RunSampleAsync(index, space[next++], engine, sampleOptions, survey.Report.Projects, projectGranularity, budget, heapLimit, cancellationToken)
                    .ConfigureAwait(false) is not { } sample)
            {
                continue;
            }

            samples.Add(sample);

            var drifted = Drift(candidates, before);
            if (drifted is not null)
            {
                throw new MutationRunAbandonedException(
                    $"sample {index} did not restore {Path.GetRelativePath(options.RepositoryRoot, drifted)}. " +
                    "Every later sample would have analysed that leftover change as well, so the run is abandoned " +
                    "rather than reported.",
                    new MutationHarnessResult(samples, projectGranularity));
            }

            index++;
        }

        return new MutationHarnessResult(samples, projectGranularity);
    }

    /// <summary>
    /// Every mutation site in the candidates, shuffled by the run's seed. Files are read in
    /// ordinal order so that a seed names the same sequence on every machine, and a file with no
    /// site contributes nothing rather than a skipped sample.
    /// </summary>
    internal static IReadOnlyList<MutationSite> SiteSpace(IReadOnlyList<string> candidates, MutationEngine engine, Random random)
    {
        var sites = new List<MutationSite>();
        foreach (var file in candidates.Order(StringComparer.Ordinal))
        {
            var text = SourceFile.FromBytes(File.ReadAllBytes(file)).Text;
            var count = engine.CountSites(file, text);
            for (var site = 0; site < count; site++)
            {
                sites.Add(new MutationSite(file, site));
            }
        }

        // Fisher-Yates, from the run's own Random so that --seed replays it.
        for (var i = sites.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (sites[i], sites[j]) = (sites[j], sites[i]);
        }

        return sites;
    }

    /// <summary>
    /// How long one project may run under a mutation, from how long the whole baseline took.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Derived rather than configured, because the only honest constant here is a multiple. A
    /// mutation changes one expression; it does not make a terminating suite four times slower, so
    /// four times the baseline separates "unlucky and slow" from "will never finish" on a fast
    /// repository and a slow one alike.
    /// </para>
    /// <para>
    /// The floor exists because the baseline is the whole suite and the budget is per project: on a
    /// repository whose suite takes two seconds, four times it would kill a project that merely had
    /// to restore something. The ceiling exists because the point is to bound a hang, and a
    /// three-hour wait is a hang whatever the multiple says.
    /// </para>
    /// <para>
    /// Found by hanging. Gating tia itself, a sample dropped the statement that stores each learned
    /// set in the type-flow fixpoint, so the fixpoint re-derived the same delta for ever. The run
    /// sat for three hours at 38 seconds of CPU and produced no verdict at all - not a miss, not a
    /// pass, and not a sample.
    /// </para>
    /// </remarks>
    internal static TimeSpan Budget(TimeSpan baseline)
    {
        var scaled = baseline * 4;

        if (scaled < TimeSpan.FromMinutes(2))
        {
            return TimeSpan.FromMinutes(2);
        }

        return scaled > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : scaled;
    }

    /// <summary>
    /// How much heap one process may hold under a mutation, from how much memory the machine has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A quarter, because the limit is per process and a run is several of them. A multi-targeted
    /// test project runs one host per framework in parallel, and the harness, MSBuild and the
    /// compiler server sit alongside - two runaway hosts at a quarter each still leave the machine
    /// standing. The floor is for small machines, where a quarter would starve a suite that is
    /// merely ordinary.
    /// </para>
    /// <para>
    /// The baseline run is not limited. There is no mutation to blame yet, and a suite that
    /// legitimately needs more should be able to say so by failing loudly there, not by turning
    /// every later sample into an out-of-memory one. A suite that needs more under a mutation than
    /// this allows is reported sample by sample, never as clean, and exporting
    /// <c>DOTNET_GCHeapHardLimit</c> before running replaces this figure.
    /// </para>
    /// </remarks>
    internal static long HeapLimit(long totalAvailableBytes) =>
        Math.Max(totalAvailableBytes / 4, 2L * 1024 * 1024 * 1024);

    /// <summary>
    /// A sample judged on exit codes alone, for a repository whose projects cannot write TRX.
    /// </summary>
    /// <remarks>
    /// The one sound inference available: a project that failed, none of whose tests the selection
    /// chose, contains a failing test that would not have run. That is a definite miss. The
    /// converse does not follow - a failed project with *some* tests selected may well have failed
    /// on a different test than the one selected - so this can never return evidence of a pass,
    /// only the absence of evidence against. <see cref="MutationHarnessResult.Passed"/> is what
    /// keeps that distinction from being quietly dropped at the end of the run.
    /// </remarks>
    private static MutationSample ProjectGranularitySample(
        MutationSample sample,
        AnalysisReport report,
        SuiteRun suite,
        HashSet<string> unfiltered)
    {
        var selectedCounts = report.Projects.ToDictionary(p => p.Name, p => p.Tests.Count, StringComparer.Ordinal);

        var misses = suite.FailedProjects
            .Where(p => !unfiltered.Contains(p) && selectedCounts.GetValueOrDefault(p) == 0)
            .Select(p => $"{p} (whole project: individual outcomes were not readable)")
            .ToList();

        return sample with
        {
            Outcome = misses.Count == 0 ? SampleOutcome.Clean : SampleOutcome.Miss,
            FailingTests = suite.FailedProjects.Count,
            SelectedTests = report.SelectedTests,
            TotalTests = report.TotalTests,
            Misses = misses,
        };
    }

    /// <summary>
    /// Names the package each unobservable project is missing, rather than the two candidates and
    /// a guess. TRX is the one format both runners emit, and which package writes it depends on the
    /// runner that project uses - so the answer is per project, and the harness already knows it.
    /// </summary>
    internal static string UnobservableMessage(
        IReadOnlyList<string> unobserved,
        IReadOnlyList<ProjectSelection> projects)
    {
        var lines = unobserved.Select(name =>
        {
            var package = projects.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal)) is { } project
                          && TestCommandBuilder.RunnerOf(project) == TestRunner.MicrosoftTestingPlatform
                ? "Microsoft.Testing.Extensions.TrxReport"
                : "Microsoft.NET.Test.Sdk";

            return $"    {name}: add {package}";
        });

        return "The harness cannot read the outcome of every test project, so no sample could prove " +
               "anything and the run is refused rather than reported as inconclusive one sample at a " +
               "time. It reads results from TRX, which needs a reporter referenced by each project:" +
               Environment.NewLine + string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// A content hash of every file a sample is allowed to touch. Not length, and not the
    /// timestamp: a restore rewrites the file so the timestamp always moves, and the commonest
    /// mutation of all - swapping <c>+</c> for <c>-</c> - does not change the length.
    /// </summary>
    internal static Dictionary<string, string> Fingerprint(IReadOnlyList<string> candidates)
    {
        var state = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in candidates)
        {
            state[file] = File.Exists(file)
                ? MutationSentinel.Hash(File.ReadAllBytes(file))
                : "absent";
        }

        return state;
    }

    /// <summary>The first file that is not as it was, or null when the tree is intact.</summary>
    internal static string? Drift(IReadOnlyList<string> candidates, Dictionary<string, string> before)
    {
        foreach (var (file, hash) in Fingerprint(candidates))
        {
            if (!before.TryGetValue(file, out var expected) || !string.Equals(expected, hash, StringComparison.Ordinal))
            {
                return file;
            }
        }

        return null;
    }

    /// <remarks>
    /// Internal so that the order around the mutation can be tested without a solution: the
    /// record before the write, the restore before the record goes (#38). A repository with no
    /// solution fails the analysis inside the sample, which is enough to watch both ends.
    /// </remarks>
    /// <returns>Null when the site offers no mutation after all, so that no sample is spent on it.</returns>
    internal async Task<MutationSample?> RunSampleAsync(
        int index,
        MutationSite site,
        MutationEngine engine,
        AnalysisOptions analysisOptions,
        IReadOnlyList<ProjectSelection> testProjects,
        bool projectGranularity,
        TimeSpan budget,
        long heapLimit,
        CancellationToken cancellationToken)
    {
        var file = site.File;

        // Bytes, not text: the file has to go back exactly as it was. See SourceFile.
        var source = SourceFile.FromBytes(await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false));
        var mutation = engine.MutateAt(file, source.Text, site.Site);

        if (mutation is null)
        {
            return null;
        }

        var relative = Path.GetRelativePath(options.RepositoryRoot, file);
        var sample = new MutationSample
        {
            Index = index,
            Outcome = SampleOutcome.Skipped,
            Member = mutation.Member,
            Description = mutation.Description,
            File = relative,
            Line = mutation.Line,
        };
        var mutated = source.Rewrite(mutation.MutatedText);
        var sentinel = MutationSentinel.Location(options.RepositoryRoot, options.CacheDirectory);

        // Before the write and outside the try: if this fails nothing has been mutated, and a
        // mutation without its record is the one thing the next run could not undo.
        MutationSentinel.Write(sentinel, relative, source.Bytes, mutated);

        try
        {
            await File.WriteAllBytesAsync(file, mutated, cancellationToken).ConfigureAwait(false);
            _log($"[{index}] {mutation.Member} {mutation.Description}  ({relative}:{mutation.Line})");

            var outcome = await new SolutionAnalyzer(analysisOptions).AnalyzeAsync(cancellationToken).ConfigureAwait(false);
            var report = outcome.Report;

            if (report.IsFullRun)
            {
                return sample with
                {
                    Outcome = SampleOutcome.Skipped,
                    // Carrying the reason, not just the fact. `analyze` has always printed why it
                    // widened - "Directory.Build.props changed - it applies to every project
                    // beneath it" - and dropping that here left the summary below guessing at a
                    // dirty working tree, which sent a reader to `git status` on a clean one.
                    SkipReason = report.FullRunReasons.Count > 0
                        ? "the analysis bailed out to a full run, so there is nothing to check: " +
                          string.Join("; ", report.FullRunReasons)
                        : "the analysis bailed out to a full run, so there is nothing to check",
                };
            }

            // Projects in report order, tests in rank order within each: exactly the order `run`
            // executes in, so a position in this list is a position in the run.
            var ordered = report.Projects.SelectMany(p => p.Tests).ToList();
            var selected = new HashSet<string>(ordered.Select(TrxParser.NormalizeTestName), StringComparer.Ordinal);
            var unfiltered = new HashSet<string>(
                report.Projects.Where(p => !p.Filtered).Select(p => p.Name), StringComparer.Ordinal);

            var suite = RunFullSuite(testProjects, _testMode, budget, heapLimit, cancellationToken);

            // Checked before the unobserved branch below, which would otherwise absorb it and tell
            // the reader to install a TRX reporter they already have.
            if (suite.TimedOut.Count > 0)
            {
                return sample with
                {
                    Outcome = SampleOutcome.TimedOut,
                    SkipReason = $"{string.Join(", ", suite.TimedOut)} ran past {budget.TotalSeconds:0}s and was killed - " +
                                 "almost always a mutation that stopped a loop terminating, which says nothing about the selection",
                };
            }

            // Also before the unobserved branch, for the same reason, and before any failure is
            // read: these failures exist and are the limit's doing, not the mutation's.
            if (suite.OutOfMemory.Count > 0)
            {
                return sample with
                {
                    Outcome = SampleOutcome.OutOfMemory,
                    SkipReason = $"{string.Join(", ", suite.OutOfMemory)} reached the heap limit - almost always a mutation " +
                                 "that made a loop allocate without end, which says nothing about the selection",
                };
            }

            if (suite.Unobserved.Count > 0 && !projectGranularity)
            {
                // Never report a clean sample from a run whose outcome could not be read: a
                // harness that says PASS when it saw nothing is worse than no harness.
                return sample with
                {
                    Outcome = SampleOutcome.Skipped,
                    SkipReason = suite.DescribeUnobserved(
                        "the harness needs Microsoft.NET.Test.Sdk (VSTest) or " +
                        "Microsoft.Testing.Extensions.TrxReport (Microsoft.Testing.Platform) to read outcomes"),
                };
            }

            if (projectGranularity)
            {
                return ProjectGranularitySample(sample, report, suite, unfiltered);
            }

            var candidates = new List<(string Project, string Test)>();

            foreach (var (project, test) in suite.Failures)
            {
                // A project running unfiltered runs everything in it, so nothing there can be missed.
                if (unfiltered.Contains(project))
                {
                    continue;
                }

                if (!IsSelected(test, selected))
                {
                    candidates.Add((project, test));
                }
            }

            // Run again, same mutation, only the projects a candidate came from. A test the
            // mutation really broke fails again; one that fails once and passes on the repeat
            // (the heap-limit test did, on an unmutated tree too, #256) is not evidence about the
            // selection. Only reached when a candidate exists, so a passing gate pays nothing.
            var unconfirmed = new List<string>();
            if (candidates.Count > 0)
            {
                var repeatProjects = testProjects.Where(p => candidates.Any(c => c.Project == p.Name)).ToList();
                var repeat = RunFullSuite(repeatProjects, _testMode, budget, heapLimit, cancellationToken);
                (candidates, unconfirmed) = ConfirmMisses(candidates, repeat);
            }

            var misses = candidates.Select(c => c.Test).ToList();

            return sample with
            {
                Outcome = misses.Count == 0 ? SampleOutcome.Clean : SampleOutcome.Miss,
                FailingTests = suite.Failures.Count,
                SelectedTests = report.SelectedTests,
                TotalTests = report.TotalTests,
                Misses = misses,
                Unconfirmed = unconfirmed,
                FirstFailurePosition = FirstFailureAt(ordered, suite.Failures),
                OrderedTests = ordered.Count,
            };
        }
        finally
        {
            // Byte-for-byte what was there, so the working tree is exactly as the sample found it.
            // This still does the work; the record only covers the kill that skips this block. It
            // goes once the restore has succeeded, and not before: a restore that threw leaves it
            // for the next run.
            await File.WriteAllBytesAsync(file, source.Bytes, CancellationToken.None).ConfigureAwait(false);
            MutationSentinel.Clear(sentinel);
        }
    }

    /// <summary>
    /// Splits candidate misses by what a second run of their projects, under the same mutation,
    /// showed: the ones that failed again, which stay misses, and the ones that passed.
    /// </summary>
    /// <remarks>
    /// A candidate stays a miss unless the repeat observed its project and the test did not fail.
    /// A repeat that timed out, ran out of memory or produced no TRX proves nothing, and an
    /// unproven clearance is how a gate starts missing misses. What this can still clear is a real
    /// miss that fails only some of the time, which is why every cleared test is reported by name
    /// and never dropped silently.
    /// </remarks>
    internal static (List<(string Project, string Test)> Confirmed, List<string> Unconfirmed) ConfirmMisses(
        IReadOnlyList<(string Project, string Test)> candidates,
        SuiteRun repeat)
    {
        var failedAgain = new HashSet<(string, string)>(repeat.Failures);
        var confirmed = new List<(string Project, string Test)>();
        var unconfirmed = new List<string>();

        foreach (var candidate in candidates)
        {
            var observed = !repeat.Unobserved.Contains(candidate.Project, StringComparer.Ordinal);
            if (observed && !failedAgain.Contains(candidate))
            {
                unconfirmed.Add(candidate.Test);
            }
            else
            {
                confirmed.Add(candidate);
            }
        }

        return (confirmed, unconfirmed);
    }

    private SuiteRun RunFullSuite(
        IReadOnlyList<ProjectSelection> projects,
        DotnetTestMode mode,
        TimeSpan? timeout,
        long? heapLimit,
        CancellationToken cancellationToken) =>
        new SuiteRunner(options.RepositoryRoot, _log).RunAll(projects, mode, timeout, heapLimit, cancellationToken);

    /// <summary>
    /// The tracked files below the solution that no project directory holds and that are not build
    /// files: the files a test can only reach by path (#168). Without them the gate mutates code
    /// only, and cannot see a file that selects nothing when it changes.
    /// </summary>
    /// <remarks>
    /// Scoped to the solution's folder, so that analysing a fixture does not mutate the rest of the
    /// repository it sits in. Binary and large files are left out: the mutation appends text.
    /// </remarks>
    internal static List<string> CollectContentCandidates(
        string repositoryRoot, string? solutionPath, IReadOnlyList<ProjectDescriptor> projects)
    {
        var scope = solutionPath is null
            ? repositoryRoot
            : Path.GetDirectoryName(Path.GetFullPath(solutionPath, repositoryRoot)) ?? repositoryRoot;

        var listing = ProcessRunner.Run("git", ["ls-files", "-z", "--", ":/"], scope);
        if (!listing.Succeeded)
        {
            return [];
        }

        var projectDirectories = projects
            .Select(p => Path.GetFullPath(p.Directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var scopeFull = Path.GetFullPath(scope).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        var files = new List<string>();
        foreach (var relative in listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.GetFullPath(relative.Trim('\n', '\r'), repositoryRoot);
            if (!full.StartsWith(scopeFull, StringComparison.OrdinalIgnoreCase) ||
                MutationEngine.IsCSharp(full) ||
                IsBuildFile(full) ||
                projectDirectories.Any(d => full.StartsWith(d, StringComparison.OrdinalIgnoreCase)) ||
                !IsMutableText(full))
            {
                continue;
            }

            files.Add(full);
        }

        return files;
    }

    private static bool IsBuildFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj" or ".props" or ".targets"
            or ".sln" or ".slnx" or ".slnf" or ".gitignore" or ".gitattributes" ||
        Path.GetFileName(path).ToLowerInvariant() is "global.json" or "nuget.config";

    private static bool IsMutableText(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 1_000_000)
        {
            return false;
        }

        var head = new byte[Math.Min(info.Length, 8192)];
        using var stream = info.OpenRead();
        stream.ReadExactly(head);
        return !head.Contains((byte)0);
    }

    /// <summary>
    /// The source files of every production project a test project reaches through references,
    /// and the names of the production projects none reaches (#39).
    /// </summary>
    internal static (List<string> Files, IReadOnlyList<string> Unreferenced) CollectCandidates(IReadOnlyList<ProjectDescriptor> projects)
    {
        var byName = projects.GroupBy(p => p.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(projects.Where(p => p.IsTestProject).SelectMany(p => p.ProjectReferences));

        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (reached.Add(name) && byName.TryGetValue(name, out var project))
            {
                foreach (var reference in project.ProjectReferences)
                {
                    queue.Enqueue(reference);
                }
            }
        }

        var files = new List<string>();
        var unreferenced = projects
            .Where(p => !p.IsTestProject && !reached.Contains(p.Name))
            .Select(p => p.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        foreach (var project in projects.Where(p => !p.IsTestProject && reached.Contains(p.Name)))
        {
            if (!Directory.Exists(project.Directory))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(project.Directory, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                    file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                files.Add(file);
            }
        }

        // Distinct: a multi-targeted project is one descriptor per framework over the same files.
        return ([.. files.Distinct(StringComparer.Ordinal)], unreferenced);
    }

}
