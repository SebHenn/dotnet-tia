using System.CommandLine;
using Tia.Core.Configuration;

namespace Tia.Cli.Commands;

/// <summary>
/// Writes the entity/config → test-project map that <c>TIA_ENTITY_MODULE_MAP</c> points at,
/// derived from repository conventions (see <see cref="EntityModuleMapBuilder"/>) so it can be
/// regenerated - never maintained by hand. The map only matters when the matching probe switch is
/// on: it narrows nothing until <c>TIA_SKIP_REFLECTION</c> and <c>TIA_ENTITY_MODULE_MAP</c> are
/// both set (see <c>SolutionAnalyzer.ApplyEntityModuleMap</c>).
/// </summary>
public static class EntityMapCommand
{
    public static Command Create(CommonOptions common)
    {
        var command = new Command(
            "entity-map",
            "Write the entity/config to test-project scope map read by TIA_ENTITY_MODULE_MAP, derived from repository conventions.");

        // No base ref, no solution: this scans the tree and writes a file, analysing no diff. An
        // option that would be ignored is a parse error here, as everywhere else (#44).
        // AddTo omits, it does not add: keep Path (the tree to scan) and Verbose, drop the rest.
        common.AddTo(command, common.Base, common.Solution, common.Json, common.NoCache, common.Full,
            common.DefaultBranch, common.NoFallbackFull, common.TypeFlow, common.CacheDirectory,
            common.MaxFilterLength, common.CoverageThreshold);

        var outOption = new Option<string?>("--out", "-o")
        {
            Description = "File to write the map JSON to. Required.",
        };
        command.Options.Add(outOption);

        command.SetAction(parseResult =>
        {
            var outPath = parseResult.GetValue(outOption);
            if (string.IsNullOrWhiteSpace(outPath))
            {
                Console.Error.WriteLine("  --out is required: where to write the map JSON.");
                return ExitCodes.Failed;
            }

            var (map, stats) = EntityModuleMapBuilder.Build(parseResult.GetValue(common.Path)!);

            var outDirectory = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(outDirectory))
            {
                Directory.CreateDirectory(outDirectory);
            }

            File.WriteAllText(outPath, map.ToJson() + Environment.NewLine);

            Console.Out.WriteLine($"  {stats.EntityFilesMapped} entity file(s) and {stats.ConfigFilesMapped} configuration file(s) mapped across {stats.Modules} module(s).");
            Console.Out.WriteLine($"  {stats.EntityNamesIndexed} entity name(s) indexed; {map.EntryCount} map entr(ies) written to {outPath}.");
            if (stats.UnmappedConfigFiles > 0)
            {
                Console.Out.WriteLine($"  {stats.UnmappedConfigFiles} configuration file(s) left unmapped (their entities resolve to no module):");
                foreach (var sample in stats.UnmappedConfigSamples)
                {
                    Console.Out.WriteLine($"    {sample}");
                }

                if (stats.UnmappedConfigFiles > stats.UnmappedConfigSamples.Count)
                {
                    Console.Out.WriteLine($"    ... and {stats.UnmappedConfigFiles - stats.UnmappedConfigSamples.Count} more");
                }
            }

            Console.Out.WriteLine();
            Console.Out.WriteLine("  Unmapped files keep the conservative default: a diff touching one leaves the selection unfiltered.");
            return ExitCodes.Ok;
        });

        return command;
    }
}
