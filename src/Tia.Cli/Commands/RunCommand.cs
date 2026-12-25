using System.CommandLine;
using Tia.Core.Infrastructure;
using Tia.Core.Reporting;
using Tia.Frameworks;
using Tia.Workspace;

namespace Tia.Cli.Commands;

/// <summary>Analyses, then invokes <c>dotnet test</c> once per project with the generated filters.</summary>
public static class RunCommand
{
    /// <summary>
    /// Why this report cannot be run, or null when it can.
    /// </summary>
    /// <remarks>
    /// A full run with no projects in it is a contradiction, and it used to be reported as
    /// success: analysis threw before the workspace loaded, the fallback report carried no
    /// projects, the "did anything get selected" filter found none, and <c>run</c> printed
    /// "nothing was impacted by this diff" and exited 0. A failure that silently runs no tests and
    /// returns green is the exact outcome the fallback exists to prevent, and it blamed the diff
    /// for a decision the failure made. It is now the one case that refuses to proceed.
    /// </remarks>
    public static string? UnrunnableFullRun(AnalysisReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        // Checked first: a workspace that resolved no tests does enumerate its test projects, so
        // the count below is satisfied and `dotnet test` would be invoked against a suite the
        // analysis never saw. Whatever came back from that - green, because a project that cannot
        // resolve its test framework has no tests to fail - would be reported as a pass.
        if (report.WorkspaceUnusable)
        {
            // The failures themselves are printed by the report just above this, so naming them
            // again here would read as a second problem.
            return "The workspace did not resolve, so the suite this would run is not the suite that was " +
                   "analysed. Fix the load first; a green run from this state proves nothing.";
        }

        return report.IsFullRun && report.Projects.Count == 0 && report.UnanalysedTestProjects.Count == 0
            ? "Analysis fell back to a full run but could not enumerate any test project, so there " +
              "is nothing to invoke. Run the suite yourself; do not treat this as a pass."
            : null;
    }

    public static Command Create(CommonOptions common)
    {
        var dryRun = new Option<bool>("--dry-run")
        {
            Description = "Print the dotnet test commands that would run, and stop.",
        };

        var failFast = new Option<bool>("--fail-fast")
        {
            Description = "Stop as soon as anything fails, instead of running the rest for a complete list.",
        };

        var budget = new Option<TimeSpan?>("--budget")
        {
            Description = "Opt-in, gives up the zero-miss guarantee: start no further test project once this long has passed (e.g. 90s, 5m, 1h), list what was deferred and exit 3. Not for the default branch or a full run.",
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }

                var token = result.Tokens[0].Value;
                var parsed = ParseBudget(token);
                if (parsed is null)
                {
                    result.AddError($"--budget: '{token}' is not a duration. Expected a whole number followed by s, m or h, such as 90s or 5m.");
                }

                return parsed;
            },
        };

        var noPrebuild = new Option<bool>("--no-prebuild")
        {
            Description = "Do not build while analysing; let dotnet test build as usual.",
        };

        var recordDurations = new Option<bool>("--record-durations")
        {
            Description = "Record what each selected test took in .tia/durations.json, for --shard-durations. Changes nothing about what runs.",
        };

        var failedFirst = new Option<bool>("--failed-first")
        {
            Description = "Run the selected tests that failed last time first, and record this run's failures for next time. Changes the order only.",
        };

        // Run's own, so that each runner is asked in its own dialect - which a hand-written
        // `-- --logger trx` gets wrong for Microsoft.Testing.Platform - and the build-ahead stays on.
        var resultsDirectory = new Option<string?>("--results-directory")
        {
            Description = "Keep TRX results here, in a folder per test project, for a test reporter or cifail. Asks each runner in its own way.",
        };

        // Analyse once, run in every shard and on every OS of a matrix (#129).
        var fromReport = new Option<string?>("--from-report")
        {
            Description = "Run the selection in this report instead of analysing: one written with --report at this commit by this version. Write it with --report-inventory to --shard it here.",
        };

        // Bare `--parallel` means one project per core; `--parallel 2` caps it.
        var parallel = new Option<int?>("--parallel")
        {
            Description = "Run test projects side by side, up to N at once (default: one per core). Needs the build done first, which run does unless arguments follow --.",
            Arity = ArgumentArity.ZeroOrOne,
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return Environment.ProcessorCount;
                }

                return CommonOptions.ParseBounded<int>(
                    result,
                    "--parallel",
                    token => int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null,
                    value => value >= 1,
                    "a whole number of projects, 1 or more");
            },
        };

        var command = new Command("run", "Analyse, then run only the impacted tests.")
        {
            // Everything after `--` is handed to dotnet test unchanged.
            TreatUnmatchedTokensAsErrors = false,
        };

        // `run` interleaves its own output with the test runner's, so there is no stream a JSON
        // document could own. `tia analyze --json` is the machine-readable form of the same
        // analysis, and the caller decides what to do with it.
        common.AddTo(command, common.Json);
        command.Options.Add(dryRun);
        command.Options.Add(failFast);
        command.Options.Add(budget);
        command.Options.Add(noPrebuild);
        command.Options.Add(failedFirst);
        command.Options.Add(recordDurations);
        command.Options.Add(parallel);
        command.Options.Add(resultsDirectory);
        command.Options.Add(fromReport);
        foreach (var option in common.Selection)
        {
            command.Options.Add(option);
        }

        command.SetAction(SolutionChoice.Refusing(async (parseResult, cancellationToken) =>
        {
            var verbose = parseResult.GetValue(common.Verbose);
            var options = common.Read(parseResult, verbose ? Console.Error.WriteLine : null);
            var passthrough = parseResult.UnmatchedTokens.ToList();
            // An option of the commands' own rather than a passthrough, so that build-ahead can
            // apply it to the build as well as to the tests instead of being switched off by it
            // (#117), and the analysis can read the code as that configuration compiles it (T1).
            // Also when it is given the way a `dotnet test` argument is, after `--`: the tests then
            // run in that configuration, and an analysis of another one would read its `#if`
            // branches as the wrong live ones. Two different answers are refused, not guessed.
            var configurationPassed = false;
            if (PassedConfiguration(passthrough) is { } passed)
            {
                configurationPassed = true;
                if (options.Configuration is { } named && !string.Equals(named, passed, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SetupException($"--configuration {named} and `-- ... {passed}` disagree about the configuration the tests run in. Give it once.");
                }

                options = options with { Configuration = passed };
            }

            var configurationName = options.Configuration;

            var isDryRun = parseResult.GetValue(dryRun);

            // Settled before the build starts, not left to the analysis. Every refusal the
            // analysis would raise before loading - several candidate solutions, none, a --path
            // that does not exist or is not in a repository - is raised here instead, before a
            // `dotnet build` is launched that nothing would then await (issues #37, #50). And a
            // single solution is handed to the build by name, so the build covers the solution
            // the analysis loads rather than whatever `dotnet build` finds alone.
            var solution = SetupException.RequireSolution(options.RepositoryRoot, options.SolutionPath);
            options = options with { SolutionPath = solution };

            var git = SetupException.RequireRepository(options.RepositoryRoot);
            var reportToRun = parseResult.GetValue(fromReport) is { Length: > 0 } fromPath ? Path.GetFullPath(fromPath) : null;

            var isFailedFirst = parseResult.GetValue(failedFirst);
            if (isFailedFirst)
            {
                options = options with { LastFailed = LastFailed.Read(options.ResolvedCacheDirectory) };
            }

            // Started before the analysis, not after it: the point is that the two do not depend on
            // each other, so whichever is shorter is free. See BuildAhead for what disqualifies it
            // and why passing `--no-build` is the part that needs care.
            var prebuild = !parseResult.GetValue(noPrebuild) && BuildAhead.Applies(isDryRun, passthrough)
                ? BuildAhead.Start(solution, options.RepositoryRoot, configurationName, cancellationToken)
                : null;

            var budgetValue = parseResult.GetValue(budget);
            if (budgetValue is not null && parseResult.GetValue(parallel) is not null)
            {
                throw new SetupException("--budget cannot be combined with --parallel: projects run side by side all start at once, so there is nothing left to defer.");
            }

            AnalysisOutcome outcome;
            if (reportToRun is not null)
            {
                // Checked before anything runs, and refused rather than guessed: see FromReport.
                var (loaded, inventory) = FromReport.Load(reportToRun, options.RepositoryRoot, git);
                if (parseResult.GetValue(common.Shard) is not null)
                {
                    if (loaded.Shard is not null)
                    {
                        throw new ReportRefusedException($"{reportToRun} is already shard {loaded.Shard.Index}/{loaded.Shard.Count}. Write the report unsharded and --shard it here.");
                    }

                    if (loaded.TestInventory is null)
                    {
                        throw new ReportRefusedException($"{reportToRun} lists only the tests it selected, and a shard is divided by all of them. Write it with --report-inventory.");
                    }
                }

                outcome = new AnalysisOutcome { Report = loaded, AllTests = inventory };
            }
            else
            {
                outcome = await common.AnalyzeAsync(parseResult, options, options.Log, cancellationToken).ConfigureAwait(false);
            }

            var report = common.ApplyShard(parseResult, outcome, options);

            Console.Out.Write(ReportRenderer.Render(report, verbose));

            if (parseResult.GetValue(common.Annotations))
            {
                Annotations.Write(report, parseResult.GetValue(common.FailOnUntested), Console.Out);
            }

            // Before anything runs, so a run that is cancelled or fails still leaves its selection
            // behind for whatever reads it afterwards.
            common.WriteReport(parseResult, common.Written(parseResult, report, options.RepositoryRoot, outcome.AllTests));
            common.WriteCodeQuality(parseResult, report);

            // Awaited unconditionally, including when nothing was selected. A build left running is
            // a process nobody is going to stop, which this branch has already paid for once.
            if (prebuild is not null)
            {
                var built = await prebuild.ConfigureAwait(false);
                if (BuildAhead.Report(built) is { } buildFailure)
                {
                    Summarise(parseResult, common, report, "The build failed, so no tests ran.");
                    return buildFailure;
                }

                passthrough = ["--no-build"];
            }

            // First, so it lands before any `--` the caller's own arguments carry for the runner.
            if (configurationName is not null && !configurationPassed)
            {
                passthrough = ["--configuration", configurationName, .. passthrough];
            }

            if (budgetValue is not null && report.IsFullRun && !isDryRun)
            {
                // A full run is the default branch's, or a diff the analysis could not bound. The
                // guarantee is the whole point of both, so a budget is refused rather than honoured.
                Console.Error.WriteLine("  --budget: refused, because this is a full run. A time box would defer tests nothing narrowed.");
                Summarise(parseResult, common, report, "--budget refused for a full run; no tests ran.");
                return ExitCodes.Inconclusive;
            }

            var exitCode = SelectiveRun.Execute(report, options, new SelectiveRunSettings(
                DryRun: isDryRun,
                FailFast: parseResult.GetValue(failFast),
                Verbose: verbose,
                RecordFailures: isFailedFirst,
                RecordDurations: parseResult.GetValue(recordDurations),
                MaxParallel: parseResult.GetValue(parallel) ?? 1,
                AnalysisServed: outcome.Served,
                // A shard's suite time is a slice of the suite, and the ledger learns T from runs.
                RecordLedger: report.Shard is null,
                ResultsDirectory: parseResult.GetValue(resultsDirectory),
                Budget: isDryRun ? null : budgetValue)
            {
                Passthrough = passthrough,
            }, cancellationToken);

            Summarise(parseResult, common, report, Outcome(report, isDryRun, exitCode));

            // After the tests, so that a gate on coverage never stops them running: the failures
            // are the more important news, and they decide the exit code when there are any.
            return exitCode == ExitCodes.Ok
                ? Untested.Gate(report, parseResult.GetValue(common.FailOnUntested)) ?? ExitCodes.Ok
                : exitCode;
        }));

        return command;
    }

    /// <summary>A whole number of seconds, minutes or hours: <c>90s</c>, <c>5m</c>, <c>1h</c>. Null when it is anything else, or zero.</summary>
    public static TimeSpan? ParseBudget(string token)
    {
        if (token.Length < 2 || !int.TryParse(token.AsSpan(0, token.Length - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            return null;
        }

        return char.ToLowerInvariant(token[^1]) switch
        {
            's' => TimeSpan.FromSeconds(amount),
            'm' => TimeSpan.FromMinutes(amount),
            'h' => TimeSpan.FromHours(amount),
            _ => null,
        };
    }

    /// <summary>One line for the summary saying what the run did, in the terms of its exit code.</summary>
    public static string Outcome(AnalysisReport report, bool dryRun, int exitCode) => exitCode switch
    {
        _ when dryRun => "Dry run: nothing was run.",
        ExitCodes.Ok when report.SelectedTests == 0 && !report.UnanalysedTestProjects.Any(p => p.Runs) =>
            report.Shard is null ? "Nothing was selected, so no tests ran." : "Nothing to run in this shard.",
        ExitCodes.Ok => report.IsFullRun ? "The tests passed." : "The selected tests passed.",
        ExitCodes.Inconclusive => "Nothing could be concluded (exit 2).",
        ExitCodes.Deferred => "The tests that ran passed, but --budget deferred some of the selection (exit 3). This is not a pass.",
        _ => $"The tests failed (exit {exitCode}).",
    };

    /// <summary>
    /// The configuration `dotnet test` is handed in the arguments after `--`: `-c X`,
    /// `--configuration X`, `--configuration=X` or a `Configuration` property, up to a second `--`
    /// which belongs to the test runner.
    /// </summary>
    private static string? PassedConfiguration(IReadOnlyList<string> passthrough)
    {
        for (var i = 0; i < passthrough.Count; i++)
        {
            var token = passthrough[i];
            if (token == "--")
            {
                return null;
            }

            if (token is "-c" or "--configuration" && i + 1 < passthrough.Count)
            {
                return passthrough[i + 1];
            }

            foreach (var prefix in new[] { "--configuration=", "-c=", "-p:Configuration=", "--property:Configuration=", "-property:Configuration=", "/p:Configuration=" })
            {
                if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && token.Length > prefix.Length)
                {
                    return token[prefix.Length..];
                }
            }
        }

        return null;
    }

    private static void Summarise(ParseResult parseResult, CommonOptions common, AnalysisReport report, string outcome)
    {
        if (parseResult.GetValue(common.Summary) is { Length: > 0 } summary)
        {
            MarkdownSummary.AppendTo(summary, report, outcome);
            Annotations.AttachSummary(summary, Console.Out);
        }
    }
}
