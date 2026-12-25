using System.CommandLine;
using System.Globalization;
using Tia.Core.Configuration;
using Tia.Core.Infrastructure;
using Tia.Workspace;

namespace Tia.DeadCode.Cli.Commands;

/// <summary>Deletes the findings the deletion oracle shows to be safe, and rebuilds to be sure.</summary>
public static class FixCommand
{
    public static Command Create()
    {
        var path = new Option<string>("--path", "-p")
        {
            Description = "Directory of the repository.",
            DefaultValueFactory = _ => Directory.GetCurrentDirectory(),
        };

        var solution = new Option<string?>("--solution", "-s")
        {
            Description = "Solution or project to fix. Discovered in --path when omitted.",
        };

        var includePublic = new Option<bool>("--include-public")
        {
            Description = "Also fix public members of libraries that nothing in the solution uses. Callers outside the solution break.",
        };

        var includeLow = new Option<bool>("--include-low-confidence")
        {
            Description = "Also check and delete findings a library may use by reflection (a mapped type's members, a scanned class). Tests, not the build, show whether they were used.",
        };

        var dryRun = new Option<bool>("--dry-run")
        {
            Description = "Say what would be deleted and write nothing.",
        };

        var allowDirty = new Option<bool>("--allow-dirty")
        {
            Description = "Fix a working tree with uncommitted changes. Without it a fix is always one `git checkout` from undone.",
        };

        var command = new Command("fix", "Delete findings that compile without them, then rebuild; put everything back if the build breaks.");
        command.Options.Add(path);
        command.Options.Add(solution);
        command.Options.Add(includePublic);
        command.Options.Add(includeLow);
        command.Options.Add(dryRun);
        command.Options.Add(allowDirty);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var root = Path.GetFullPath(parseResult.GetValue(path)!);
            var preview = parseResult.GetValue(dryRun);

            if (!preview && !parseResult.GetValue(allowDirty))
            {
                var status = ProcessRunner.Run("git", ["status", "--porcelain"], root, TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
                if (!status.Succeeded || status.StandardOutput.Trim().Length > 0)
                {
                    Console.Error.WriteLine("Refusing to fix: the working tree is not clean (or is not a git repository), so the fix could not be told apart from your changes. Commit, or pass --allow-dirty.");
                    return ExitCodes.Inconclusive;
                }
            }

            DeadCodeConfig config;
            string solutionPath;
            SolutionGraph? graph;
            try
            {
                config = DeadCodeConfig.Load(root);
                var requested = parseResult.GetValue(solution);
                solutionPath = SetupException.RequireSolution(root, requested is null ? null : Path.GetFullPath(requested, root));
                graph = await FullLoad.LoadAsync(root, solutionPath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SetupException or AmbiguousSolutionException or ConfigFileException)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCodes.Inconclusive;
            }

            if (graph is null)
            {
                return ExitCodes.Inconclusive;
            }

            var projects = OracleCommand.ProjectsOf(graph);
            if (OracleGate.Refusal([], OracleGate.BrokenBaselines(projects, cancellationToken), allowPartial: false) is { } refusal)
            {
                Console.Error.WriteLine(refusal);
                return ExitCodes.Inconclusive;
            }

            var report = ScanCommand.Scan(root, graph, config, parseResult.GetValue(includePublic) || config.IncludePublic, cancellationToken);
            Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{report.Findings.Count:N0} findings; checking each by deleting it..."));

            var skipped = parseResult.GetValue(includeLow) ? 0 : report.Findings.Count(finding => finding.Confidence == Confidence.Low);
            if (skipped > 0)
            {
                Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{skipped:N0} low-confidence findings left alone (--include-low-confidence to fix them)."));
            }

            var verdicts = DeadCodeFixer.Verdicts(root, projects, report.Findings, parseResult.GetValue(includeLow), cancellationToken);
            var safe = verdicts.Where(verdict => verdict.Outcome == DeletionOutcome.Safe).Select(verdict => verdict.Finding).ToList();
            var plan = DeadCodeFixer.Plan(root, projects, safe, cancellationToken);

            // Before anything is printed as deleted: a file that cannot be written back safely is
            // kept, and so are the findings in it (TR11).
            var inputs = FixApplier.Read(root, plan.Files.Keys);
            var deleted = plan.Deleted.Where(finding => !inputs.Left.ContainsKey(finding.File)).ToList();
            var kept = plan.Skipped.Concat(plan.Deleted.Where(finding => inputs.Left.ContainsKey(finding.File))
                .Select(finding => (finding, $"its file is kept: {inputs.Left[finding.File]}"))).ToList();

            foreach (var finding in deleted)
            {
                Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  delete {finding.File}:{finding.Line} {finding.Symbol}"));
            }

            foreach (var (finding, reason) in kept)
            {
                Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  keep   {finding.File}:{finding.Line} {finding.Symbol} ({reason})"));
            }

            var left = report.Findings.Count - deleted.Count;
            Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{deleted.Count:N0} of {report.Findings.Count:N0} deletable; {left:N0} stay."));

            if (preview || inputs.Originals.Count == 0)
            {
                return ExitCodes.Clean;
            }

            Console.Out.WriteLine($"Rewriting {inputs.Originals.Count:N0} files, then building to check...");

            // The oracle checked each deletion in memory; the build is what the compiler says about
            // them all together. Anything it dislikes undoes the whole fix, because naming which
            // deletion it disliked is a guess. So does cancelling, or anything throwing: the files
            // are put back before the exception goes on.
            string[] errors = [];
            var built = FixApplier.Apply(root, plan.Files, inputs.Originals, () =>
            {
                var build = ProcessRunner.Run("dotnet", ["build", solutionPath, "--nologo", "-v", "q"], root, cancellationToken: cancellationToken);
                errors = [.. build.StandardOutput.Split('\n').Where(line => line.Contains("error ", StringComparison.Ordinal)).Distinct().Take(10)];
                return build.Succeeded;
            });

            if (built)
            {
                Console.Out.WriteLine("The build passed. Review with `git diff`; tests were not run.");
                return ExitCodes.Clean;
            }

            Console.Error.WriteLine("The build failed after the fix, so every file was put back:");
            foreach (var line in errors)
            {
                Console.Error.WriteLine("  " + line.Trim());
            }

            return ExitCodes.Inconclusive;
        });

        return command;
    }
}
