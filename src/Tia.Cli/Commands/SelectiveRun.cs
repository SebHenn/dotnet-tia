using Tia.Core.Infrastructure;
using Tia.Core.Reporting;
using Tia.Core.Validation;
using Tia.Frameworks;
using Tia.Workspace;

namespace Tia.Cli.Commands;

/// <param name="RecordLedger">
/// Whether to append what this run cost to <c>.tia/runs.jsonl</c>. False under <c>watch</c>: the
/// ledger's job is to answer "what does the whole suite cost on this repository", and a watch loop
/// would fill it with dozens of partial selections taken seconds apart, which is the same distortion
/// <c>--fail-fast</c> is already kept out of it for.
/// </param>
/// <param name="AnalysisServed">
/// Whether <c>tia server</c> did the analysis, which the ledger records and judges the run by: a
/// served analysis costs a fraction of one done here (#97).
/// </param>
/// <param name="RecordDurations">
/// Ask each runner that can for TRX, and fold what each test took into
/// <c>.tia/durations.json</c>, for <c>--shard-durations</c> (#91).
/// </param>
/// <param name="MaxParallel">
/// How many projects may run at once (#74). 1 runs them in turn, streaming output as it comes.
/// </param>
/// <param name="RecordFailures">
/// Ask each runner that can for TRX, and record which tests failed in <c>.tia/last-failed.json</c>
/// for the next <c>run --failed-first</c> (#72).
/// </param>
/// <param name="Budget">
/// <c>run --budget</c>: no further project is started once this much time has passed since the
/// first one began. Checked between projects, so a project already running is never cut short and
/// the budget can be overrun by up to one project. Projects not started are deferred, listed, and
/// make the run exit <see cref="ExitCodes.Deferred"/> rather than 0.
/// </param>
/// <param name="ResultsDirectory">
/// Ask each runner that can for TRX, into a folder per project under this directory, and leave it
/// there for a test reporter or cifail (#118). Null keeps no results.
/// </param>
public sealed record SelectiveRunSettings(
    bool DryRun = false,
    bool FailFast = false,
    bool Verbose = false,
    bool RecordLedger = true,
    bool RecordFailures = false,
    int MaxParallel = 1,
    bool RecordDurations = false,
    bool AnalysisServed = false,
    string? ResultsDirectory = null,
    TimeSpan? Budget = null)
{
    /// <summary>Everything the caller wrote after <c>--</c>, handed to `dotnet test` unchanged.</summary>
    public IReadOnlyList<string> Passthrough { get; init; } = [];
}

/// <summary>
/// Invokes <c>dotnet test</c> for the projects a report selected.
/// </summary>
/// <remarks>
/// Shared by <c>run</c> and <c>watch</c> rather than copied, because everything subtle about
/// executing a selection lives here: the refusal to report success for a full run that names no
/// project, the two-wave split and the ledger arithmetic that decides whether to take it, the
/// first-failure exit code, and which runs are allowed to teach the ledger what a suite costs.
/// A second copy of that would drift, and the drift would be silent.
/// </remarks>
public static class SelectiveRun
{
    public static int Execute(
        AnalysisReport report,
        AnalysisOptions options,
        SelectiveRunSettings settings,
        CancellationToken cancellationToken)
    {
        if (RunCommand.UnrunnableFullRun(report) is { } refusal)
        {
            Console.Error.WriteLine($"  {refusal}");
            Console.Error.WriteLine();

            // Distinguished from an ordinary test failure on purpose: nothing ran, so 1 would
            // claim a result this command never obtained. It is the same answer `analyze` and
            // `shadow` give when they cannot conclude anything.
            return report.WorkspaceUnusable ? ExitCodes.Inconclusive : ExitCodes.Failed;
        }

        // One invocation per multi-targeted project wherever its frameworks selected the same
        // tests, rather than one per framework that each ran all of them (#67).
        var selectedProjects = report.Projects.Where(p => p.SelectedTests > 0).ToList();
        var projects = TestCommandBuilder.Coalesce(selectedProjects).ToList();
        var foldedFrameworks = TestCommandBuilder.FoldedProjects(selectedProjects);

        // A VSTest filter in a file arrives as --settings, and the caller's own --settings would
        // have to give way to it. Theirs wins, and the project runs whole, as any filter this long
        // did before it could go in a file (#90).
        for (var i = 0; i < projects.Count; i++)
        {
            if (FilterFiles.ConflictsWith(projects[i], settings.Passthrough))
            {
                Console.Out.WriteLine($"  {projects[i].Name} runs whole: its filter is too long for the command line, and would have to be " +
                                      "passed with --settings, which the arguments after -- already give.");
                Console.Out.WriteLine();
                projects[i] = projects[i] with
                {
                    Filtered = false,
                    FilterInFile = false,
                    FilterArguments = [],
                    FirstWave = null,
                    SelectedTests = projects[i].TotalTests,
                };
            }
        }

        // Run whole, after the analysed projects: an F# or VB test project has no tests to
        // select, so one that could be affected runs unfiltered (#44).
        projects.AddRange(report.UnanalysedTestProjects.Where(p => p.Runs).Select(p => new ProjectSelection
        {
            Name = p.Name,
            ProjectPath = p.ProjectPath,
            Framework = "Unknown",
            Runner = "VsTest",
            TotalTests = 0,
            SelectedTests = 0,
            Filtered = false,
            UnfilteredReason = $"{p.Language}, not analysed",
        }));

        if (projects.Count == 0)
        {
            Console.Out.WriteLine(report.Shard is { } shard
                ? $"  Nothing to run in shard {shard.Index}/{shard.Count} - the other shards have the whole selection."
                : "  Nothing to run - no test was impacted by this diff.");
            Console.Out.WriteLine();
            return ExitCodes.Ok;
        }

        var cacheDirectory = options.ResolvedCacheDirectory;

        // Read once, before anything runs: what the suite has cost on this repository is what
        // decides whether a second invocation per project is worth its own start-up.
        var ledger = options.UseCache ? RunLedger.Assess(RunLedger.Read(cacheDirectory), settings.AnalysisServed) : null;

        var exitCode = 0;
        var mode = TestCommandBuilder.ModeOf(report);
        var suiteStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var ran = false;
        var abandoned = false;

        // Outside the repository: nothing a run writes for its own bookkeeping belongs in the tree
        // the next diff is taken of. Unless results were asked for, in which case they go where
        // the caller said and stay there.
        var kept = settings.ResultsDirectory is { Length: > 0 } resultsDirectory ? Path.GetFullPath(resultsDirectory) : null;
        var trxDirectory = kept ?? ((settings.RecordFailures || settings.RecordDurations) && !settings.DryRun
            ? Directory.CreateTempSubdirectory("tia-results-").FullName
            : null);
        var runStarted = DateTime.UtcNow;

        if (kept is not null)
        {
            foreach (var project in projects.Where(p => !p.WritesTrx))
            {
                Console.Out.WriteLine($"  {project.Name} cannot write TRX, so it leaves no results in {kept}: " +
                                      (project.Runner == "MicrosoftTestingPlatform"
                                          ? "it runs on Microsoft.Testing.Platform, which needs Microsoft.Testing.Extensions.TrxReport."
                                          : "its test runner was not recognised."));
            }
        }

        // Kept after a dry run, whose printed command names them and is meant to be runnable.
        using var filterFiles = new FilterFiles { Keep = settings.DryRun };

        // Side by side only against binaries that are already built (#74): two `dotnet test`
        // invocations that each build would build the projects they share at the same time.
        var parallel = settings.MaxParallel > 1 && !settings.DryRun && projects.Count > 1;
        if (parallel && !BuildsNothing(settings.Passthrough))
        {
            Console.Out.WriteLine("  --parallel: running one project at a time, because these invocations would each build. " +
                                  "Let `run` build ahead (pass nothing after --), or pass --no-build after --.");
            Console.Out.WriteLine();
            parallel = false;
        }

        ProjectRun RunProject(ProjectSelection project, int index, RunOutput output, CancellationToken token)
        {
            var projectRan = false;
            var projectExit = 0;

            // Asked for, so taken without consulting the ledger (#72).
            var lastFailed = project.FirstWave is { LastFailed: true } failedWave ? failedWave : null;

            var split = lastFailed is null && project.FirstWave is { } candidate
                ? RunLedger.AssessSplit(ledger, candidate.TestCount, project.SelectedTests, report.TotalTests)
                : null;

            if (settings.Verbose && split is { Split: false })
            {
                output.Line($"  {project.Name} runs in one invocation: {split.Explanation}");
            }

            // Two invocations, nearest tests first. The remainder still runs by default: the
            // wave buys the developer the failure in seconds, and stopping there would take
            // away the complete list that a pull request needs. `--fail-fast` is for when the
            // first answer is the only one wanted.
            var divided = lastFailed ?? (split is { Split: true } ? project.FirstWave : null);

            List<IReadOnlyList<string>> waves = divided is null
                ? [project.FilterArguments]
                : [divided.FilterArguments, divided.RemainderFilterArguments];

            if (lastFailed is not null)
            {
                output.Line(project.Filtered
                    ? $"  {lastFailed.TestCount} of {project.SelectedTests} first - the classes of tests that failed last time."
                    : $"  {lastFailed.TestCount} first - the classes of tests that failed last time; they run again with the rest of the project.");
                output.Line(string.Empty);
            }
            else if (divided is not null)
            {
                output.Line($"  Nearest {divided.TestCount} of {project.SelectedTests} first - {split!.Explanation}.");
                output.Line(string.Empty);
            }

            // One directory per project, so that two runners writing at once never pick the same
            // report name. Named after the project where someone else reads them.
            var projectTrx = trxDirectory is null
                ? null
                : Path.Combine(trxDirectory, kept is null
                    ? index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : ResultsFolder(project, report.Shard));

            for (var w = 0; w < waves.Count; w++)
            {
                // A wave of a project that otherwise runs whole still has a filter to pass.
                var invoked = w == 0 && divided is not null && !project.Filtered ? project with { Filtered = true } : project;

                var requireTests = !(project.TargetFramework is null && foldedFrameworks.Contains(project.ProjectPath));
                var arguments = TestCommandBuilder.Build(invoked, mode, settings.Passthrough, waves[w], projectTrx, filterFiles, requireTests);

                output.Line($"  > {TestCommandBuilder.Describe(arguments)}");
                output.Line(string.Empty);

                var waveExit = 0;
                if (!settings.DryRun)
                {
                    projectRan = true;
                    waveExit = ProcessRunner.RunStreaming("dotnet", arguments, options.RepositoryRoot, output.Line, output.Error, token);
                }

                // The first failure, not the last. docs/usage.md has always documented "the
                // exit code of the first failing dotnet test" while the loop overwrote it with
                // each later failure - so a run whose first project failed with a distinctive
                // code reported whatever the last one happened to return.
                if (waveExit != 0 && projectExit == 0)
                {
                    projectExit = waveExit;
                }

                if (waveExit != 0 && settings.FailFast)
                {
                    return new ProjectRun(projectExit, projectRan, Abandoned: true);
                }
            }

            return new ProjectRun(projectExit, projectRan, Abandoned: false);
        }

        var results = parallel
            ? RunSideBySide(projects, settings, RunProject, cancellationToken)
            : RunInTurn(projects, RunProject, cancellationToken, settings.Budget is { } budget ? () => System.Diagnostics.Stopwatch.GetElapsedTime(suiteStarted) < budget : null);

        ran = results.Any(r => r.Ran);
        abandoned = results.Any(r => r.Abandoned);

        // In project order rather than finishing order, so the code reported does not depend on
        // which project happened to be quicker.
        exitCode = results.Select(r => r.Exit).FirstOrDefault(e => e != 0);

        // Only the budget leaves projects unstarted without `abandoned`, and --budget is refused
        // with --parallel, where RunSideBySide would start them all. Everything not started is
        // listed and the exit code cannot be 0: a failure outranks it (the budget never hides one),
        // and otherwise the run says it did not finish.
        var deferred = abandoned || settings.Budget is null ? [] : projects.Skip(results.Count).ToList();
        if (deferred.Count > 0)
        {
            Console.Out.WriteLine();
            Console.Out.WriteLine($"  Budget of {settings.Budget!.Value.TotalSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}s reached: {deferred.Count} project(s) selected by the analysis were NOT run:");
            foreach (var project in deferred)
            {
                Console.Out.WriteLine($"    {project.Name} ({(project.Filtered ? project.SelectedTests.ToString(System.Globalization.CultureInfo.InvariantCulture) + " selected tests" : "whole project")})");
            }

            Console.Out.WriteLine("  This is not a pass. Run them without --budget before merging.");
            Console.Out.WriteLine();
            exitCode = exitCode != 0 ? exitCode : ExitCodes.Deferred;
        }

        if (abandoned)
        {
            Console.Out.WriteLine();
            Console.Out.WriteLine(parallel
                ? "  Stopped at the first failure (--fail-fast); projects still running were stopped and the rest did not start."
                : "  Stopped at the first failure (--fail-fast); the rest of the selection did not run.");
            Console.Out.WriteLine();
        }

        if (trxDirectory is not null)
        {
            try
            {
                // This run's only: a kept directory can hold an earlier run's reports, and folding
                // those in would record failures that no longer happen.
                var outcomes = Directory.EnumerateFiles(trxDirectory, "*.trx", SearchOption.AllDirectories)
                    .Where(file => kept is null || File.GetLastWriteTimeUtc(file) >= runStarted)
                    .SelectMany(ReadOrEmpty)
                    .ToList();

                if (settings.RecordDurations)
                {
                    RecordDurations(outcomes, cacheDirectory);
                }

                if (settings.RecordFailures)
                {
                    RecordFailures(outcomes, cacheDirectory, options.LastFailed, projects, settings.Verbose);
                }
            }
            finally
            {
                try
                {
                    if (kept is null)
                    {
                        Directory.Delete(trxDirectory, recursive: true);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A leftover temp directory is not worth failing a run over.
                }
            }

            if (kept is not null && ran)
            {
                Console.Out.WriteLine();
                Console.Out.WriteLine($"  Test results: {kept}");
            }
        }

        // The suite is the one term of the break-even the tool spawns and never measured, so
        // `Worth it if the full suite takes more than 14s` could be printed by a tool that had
        // just watched that suite take two. Recorded here and nowhere else: `analyze` runs no
        // tests, so it has nothing to observe.
        //
        // Not recorded when `--fail-fast` cut the run short: the suite time would be however
        // far it got, and a ledger that learned "the suite takes 3s" from a run that stopped
        // after one project would understate T for every later decision that reads it.
        // Nor from a parallel run, whose wall-clock is not the suite time the break-even compares
        // a selection against.
        if (ran && !abandoned && deferred.Count == 0 && !parallel && options.UseCache && settings.RecordLedger)
        {
            RunLedger.Append(cacheDirectory, new RunRecord(
                At: DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                HeadCommit: report.HeadCommit ?? string.Empty,
                FullRun: report.IsFullRun,
                AnalysisSeconds: report.ElapsedSeconds,
                SuiteSeconds: System.Diagnostics.Stopwatch.GetElapsedTime(suiteStarted).TotalSeconds,
                SelectedTests: report.SelectedTests,
                TotalTests: report.TotalTests,
                Served: settings.AnalysisServed));

            if (RunLedger.Assess(RunLedger.Read(cacheDirectory), settings.AnalysisServed) is { } verdict &&
                RunLedger.Advice(verdict) is { } advice)
            {
                Console.Out.WriteLine();
                Console.Out.WriteLine($"  {advice}");
                Console.Out.WriteLine("  `dotnet tia stats` shows the figures behind this.");
                Console.Out.WriteLine();
            }
        }

        return exitCode;
    }

    public sealed record ProjectRun(int Exit, bool Ran, bool Abandoned);

    public delegate ProjectRun ProjectRunner(ProjectSelection project, int index, RunOutput output, CancellationToken cancellationToken);

    public static List<ProjectRun> RunInTurn(
        IReadOnlyList<ProjectSelection> projects,
        ProjectRunner run,
        CancellationToken cancellationToken,
        Func<bool>? mayStart = null)
    {
        var console = RunOutput.Console();
        var results = new List<ProjectRun>();

        for (var i = 0; i < projects.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Never before the first project: a budget that ran nothing would defer the whole selection.
            if (i > 0 && mayStart is not null && !mayStart())
            {
                break;
            }

            var result = run(projects[i], i, console, cancellationToken);
            results.Add(result);

            if (result.Abandoned)
            {
                break;
            }
        }

        return results;
    }

    /// <summary>
    /// Up to <see cref="SelectiveRunSettings.MaxParallel"/> projects at once (#74). Each project's
    /// output is held and printed whole when it finishes, because interleaved lines from several
    /// runners cannot be read; the order between projects is the order they finish in.
    /// </summary>
    public static List<ProjectRun> RunSideBySide(
        IReadOnlyList<ProjectSelection> projects,
        SelectiveRunSettings settings,
        ProjectRunner run,
        CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(settings.MaxParallel);
        var printing = new object();

        var tasks = projects.Select((project, index) => Task.Run(() =>
        {
            try
            {
                slots.Wait(stop.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // --fail-fast stopped the run before this project started.
                return new ProjectRun(0, Ran: false, Abandoned: true);
            }

            var buffer = RunOutput.Buffered();
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var result = run(project, index, buffer, stop.Token);
                if (result.Abandoned)
                {
                    stop.Cancel();
                }

                lock (printing)
                {
                    var seconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
                    Console.Out.WriteLine(FormattableString.Invariant($"  -- {project.Name}: exit {result.Exit}, {seconds:0.0}s"));
                    buffer.WriteTo(Console.Out, Console.Error);
                }

                return result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lock (printing)
                {
                    Console.Out.WriteLine($"  -- {project.Name}: stopped (--fail-fast)");
                }

                return new ProjectRun(0, Ran: true, Abandoned: true);
            }
            finally
            {
                slots.Release();
            }
        })).ToArray();

        return [.. Task.WhenAll(tasks).GetAwaiter().GetResult()];
    }

    /// <summary>Whether the caller's arguments stop <c>dotnet test</c> building: <c>--no-build</c> before any <c>--</c>.</summary>
    public static bool BuildsNothing(IReadOnlyList<string> passthrough) =>
        passthrough.TakeWhile(a => a != "--").Contains("--no-build", StringComparer.Ordinal);

    /// <summary>
    /// The folder a project's kept results go in: <c>Name[-framework][-shard-i]</c>, so that the
    /// instances of a multi-targeted project and the shards of one selection never share one.
    /// </summary>
    public static string ResultsFolder(ProjectSelection project, ShardInfo? shard)
    {
        var name = project.Name;
        if (project.TargetFramework is { } framework)
        {
            // A multi-targeted instance is already called Name(framework).
            var suffix = "(" + framework + ")";
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                name = name[..^suffix.Length];
            }

            name += "-" + framework;
        }

        if (shard is not null)
        {
            name += string.Create(System.Globalization.CultureInfo.InvariantCulture, $"-shard-{shard.Index}");
        }

        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
    }

    /// <summary>
    /// Folds this run's TRX outcomes into the record of last failures. What ran takes this run's
    /// outcome; what did not, keeps the one it had.
    /// </summary>
    private static void RecordFailures(
        IReadOnlyList<TestOutcome> outcomes,
        string cacheDirectory,
        IReadOnlySet<string> previous,
        IReadOnlyList<ProjectSelection> projects,
        bool verbose)
    {
        if (verbose)
        {
            foreach (var project in projects.Where(p => !p.WritesTrx))
            {
                Console.Out.WriteLine($"  {project.Name} cannot write TRX, so --failed-first does not record its failures.");
            }
        }

        if (outcomes.Count == 0)
        {
            return;
        }

        var failed = outcomes.Where(o => o.Result.Equals("Failed", StringComparison.OrdinalIgnoreCase)).Select(o => o.Name).ToList();
        LastFailed.Write(cacheDirectory, LastFailed.Merge(previous, outcomes.Select(o => o.Name), failed));

        if (failed.Count > 0)
        {
            Console.Out.WriteLine();
            Console.Out.WriteLine($"  {failed.Distinct(StringComparer.Ordinal).Count()} failing test(s) recorded; `run --failed-first` runs them first next time.");
        }
    }

    /// <summary>Folds what each test took this run into the durations record (#91). Never fails the run.</summary>
    private static void RecordDurations(IReadOnlyList<TestOutcome> outcomes, string cacheDirectory)
    {
        // A parameterised test is several results under one name, and costs all of them.
        var observed = outcomes
            .Where(o => o.Seconds is not null)
            .GroupBy(o => o.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(o => o.Seconds!.Value), StringComparer.Ordinal);

        if (observed.Count == 0)
        {
            return;
        }

        var path = TestDurations.PathIn(cacheDirectory);
        var previous = File.Exists(path) && TestDurations.Read(path, out _) is { } record
            ? record.Seconds
            : new Dictionary<string, double>(StringComparer.Ordinal);

        if (TestDurations.Write(path, TestDurations.Merge(previous, observed)))
        {
            Console.Out.WriteLine();
            Console.Out.WriteLine($"  Recorded what {observed.Count} test(s) took in {path}; `--shard-durations` balances shards by it.");
        }
    }

    /// <summary>Names as the selection writes them: a theory's arguments are not part of it.</summary>
    private static IEnumerable<TestOutcome> ReadOrEmpty(string trx)
    {
        try
        {
            return [.. TrxParser.Parse(trx).Select(o => o with { Name = TrxParser.NormalizeTestName(o.Name) })];
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            return [];
        }
    }
}
