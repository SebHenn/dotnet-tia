using System.CommandLine;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Tia.Core.Configuration;
using Tia.Workspace;

namespace Tia.DeadCode.Cli.Commands;

/// <summary>Reports what a solution no longer uses.</summary>
public static class ScanCommand
{
    public static Command Create()
    {
        var path = new Option<string>("--path", "-p")
        {
            Description = "Directory of the repository to scan.",
            DefaultValueFactory = _ => Directory.GetCurrentDirectory(),
        };

        var solution = new Option<string?>("--solution", "-s")
        {
            Description = "Solution or project to scan. Discovered in --path when omitted.",
        };

        var verbose = new Option<bool>("--verbose", "-v")
        {
            Description = "Print what the load and the graph build are doing.",
        };

        var includePublic = new Option<bool>("--include-public")
        {
            Description = "Also report public members of libraries that nothing in the solution uses.",
        };

        var json = new Option<bool>("--json")
        {
            Description = "Write the report as JSON to standard output.",
        };

        var sarif = new Option<bool>("--sarif")
        {
            Description = "Write the report as SARIF 2.1.0 to standard output.",
        };

        var baselinePath = new Option<string?>("--baseline")
        {
            Description = "Report only findings this baseline file does not hold.",
        };

        var writeBaseline = new Option<string?>("--write-baseline")
        {
            Description = "Write the current findings to this file as the new baseline, and exit 0.",
        };

        var command = new Command("scan", "Report code nothing reaches from an entry point or a test.");
        command.Options.Add(includePublic);
        command.Options.Add(json);
        command.Options.Add(sarif);
        command.Options.Add(baselinePath);
        command.Options.Add(writeBaseline);
        command.Options.Add(path);
        command.Options.Add(solution);
        command.Options.Add(verbose);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var root = Path.GetFullPath(parseResult.GetValue(path)!);
            var solutionPath = parseResult.GetValue(solution);

            DeadCodeConfig config;
            SolutionGraph solutionGraph;
            try
            {
                config = DeadCodeConfig.Load(root);
                solutionGraph = await SolutionGraph.LoadAsync(
                    root,
                    solutionPath is null ? null : Path.GetFullPath(solutionPath, root),
                    parseResult.GetValue(verbose) ? Console.Error.WriteLine : null,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SetupException or AmbiguousSolutionException or ConfigFileException)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCodes.Inconclusive;
            }

            // A project that is missing from the graph contributes no references, so everything
            // only it uses would be reported as dead.
            if (solutionGraph.Problems.Count > 0)
            {
                Console.Error.WriteLine("Nothing can be concluded: the solution did not load in full.");
                foreach (var problem in solutionGraph.Problems)
                {
                    Console.Error.WriteLine($"  x {problem}");
                }

                return ExitCodes.Inconclusive;
            }

            var report = Scan(root, solutionGraph, config, parseResult.GetValue(includePublic) || config.IncludePublic, cancellationToken);

            if (parseResult.GetValue(writeBaseline) is { } target)
            {
                await File.WriteAllTextAsync(Path.GetFullPath(target, root), Baseline.From(report).ToJson(), cancellationToken).ConfigureAwait(false);
                Console.Error.WriteLine($"Baseline of {report.Findings.Count:N0} findings written to {target}.");
                return ExitCodes.Clean;
            }

            if (parseResult.GetValue(baselinePath) is { } source)
            {
                var full = Path.GetFullPath(source, root);
                try
                {
                    var baseline = Baseline.Parse(await File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false), full);
                    var (fresh, accepted) = baseline.Apply(report);
                    report = fresh;
                    Console.Error.WriteLine($"{accepted:N0} findings accepted by the baseline.");
                }
                catch (Exception ex) when (ex is ConfigFileException or IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine(ex.Message);
                    return ExitCodes.Inconclusive;
                }
            }

            if (parseResult.GetValue(sarif))
            {
                Console.Out.WriteLine(Sarif.Write(report));
            }
            else if (parseResult.GetValue(json))
            {
                Console.Out.WriteLine(report.ToJson());
            }
            else
            {
                Print(report);
            }

            return report.Findings.Count == 0 ? ExitCodes.Clean : ExitCodes.Findings;
        });

        return command;
    }

    /// <summary>Gathers the roots a loaded solution has, sweeps from them and reports the rest.</summary>
    public static DeadCodeReport Scan(
        string root,
        SolutionGraph solutionGraph,
        DeadCodeConfig config,
        bool includePublic,
        CancellationToken cancellationToken = default)
    {
        var (result, roots) = SweepWithRoots(solutionGraph, includePublic, cancellationToken);
        var reflective = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in solutionGraph.Projects)
        {
            foreach (var (key, reason) in ReflectionExposure.Of(project.Compilation, cancellationToken))
            {
                reflective.TryAdd(key, reason);
            }
        }

        return DeadCodeReport.Create(root, solutionGraph.Graph, result, config, roots, solutionGraph.Tests.Count, reflective);
    }

    /// <summary>The sweep a scan does, for a caller that wants the reasons and not the report.</summary>
    public static ReachabilityResult Sweep(SolutionGraph solutionGraph, bool includePublic, CancellationToken cancellationToken = default) =>
        SweepWithRoots(solutionGraph, includePublic, cancellationToken).Result;

    private static (ReachabilityResult Result, int Roots) SweepWithRoots(SolutionGraph solutionGraph, bool includePublic, CancellationToken cancellationToken)
    {
        var graph = solutionGraph.Graph;
        var roots = Reachability.EntryPoints(graph)
            .Concat(solutionGraph.Tests.SelectMany(test => new[] { test.SymbolKey, test.ClassKey }))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var project in solutionGraph.Projects)
        {
            roots.UnionWith(CompilationRoots.AssemblyAttributes(project.Compilation));
            roots.UnionWith(CompilationRoots.ExternalInterfaceImplementations(project.Compilation, cancellationToken));
            roots.UnionWith(CompilationRoots.PairedOperators(project.Compilation, cancellationToken));
            roots.UnionWith(CompilationRoots.PartialMethodDeclarations(project.Compilation, cancellationToken));
            roots.UnionWith(CompilationRoots.ReflectionDiscoveredTypes(project.Compilation, cancellationToken));
            roots.UnionWith(CompilationRoots.AnnotatedRoots(project.Compilation, cancellationToken));

            // A library's public members are called by assemblies that are not in the solution.
            // An executable's and a test project's are called by nobody.
            if (!includePublic &&
                !project.Descriptor.IsTestProject &&
                project.Compilation.Options.OutputKind is OutputKind.DynamicallyLinkedLibrary or OutputKind.NetModule)
            {
                roots.UnionWith(CompilationRoots.PublicApi(project.Compilation, cancellationToken));
            }
        }

        var compilations = solutionGraph.Projects.Select(project => project.Compilation).ToList();
        var named = TestClassFields.NamesGivenToAttributes(compilations, cancellationToken);
        var released = new HashSet<string>(StringComparer.Ordinal);
        foreach (var compilation in compilations)
        {
            released.UnionWith(TestClassFields.Unnamed(compilation, named, cancellationToken));
        }

        return (Reachability.Sweep(graph, roots, released, cancellationToken), roots.Count);
    }

    private static void Print(DeadCodeReport report)
    {
        foreach (var file in report.Findings.GroupBy(finding => finding.File, StringComparer.Ordinal))
        {
            Console.Out.WriteLine(file.Key);
            foreach (var finding in file)
            {
                Console.Out.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {finding.Line,5}  {finding.Kind,-8} {finding.Symbol}{(finding.Confidence == Confidence.Low ? $"  (low confidence: {finding.Reason})" : string.Empty)}"));
            }
        }

        Console.Out.WriteLine();
        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{report.Findings.Count:N0} unreached of {report.Declarations:N0} declarations ({report.Roots:N0} roots, {report.Tests:N0} tests)"));

        if (report.Ignored > 0)
        {
            Console.Out.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{report.Ignored:N0} more matched a pattern in {DeadCodeConfig.FileName} and are not listed"));
        }

        foreach (var kind in report.Findings.GroupBy(finding => finding.Kind, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {kind.Count(),6:N0} {kind.Key}"));
        }
    }
}
