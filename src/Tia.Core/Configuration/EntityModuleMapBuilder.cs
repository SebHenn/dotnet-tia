using System.Text.RegularExpressions;

namespace Tia.Core.Configuration;

/// <summary>What a repository's convention scan found, so <c>entity-map</c> can say what it derived and from what.</summary>
/// <param name="Modules">Module slugs that own at least one test project, and so can appear in a scope.</param>
/// <param name="EntityFilesMapped">Entity files whose module resolved.</param>
/// <param name="ConfigFilesMapped">Configuration files whose entity resolved to a mapped module.</param>
/// <param name="EntityNamesIndexed">Distinct entity type names the index holds.</param>
/// <param name="UnmappedConfigFiles">Configuration files left out because an entity argument resolved to no module.</param>
/// <param name="UnmappedConfigSamples">The first few unmapped configuration files, for the console summary.</param>
public sealed record EntityModuleMapStats(
    int Modules,
    int EntityFilesMapped,
    int ConfigFilesMapped,
    int EntityNamesIndexed,
    int UnmappedConfigFiles,
    IReadOnlyList<string> UnmappedConfigSamples);

/// <summary>
/// Derives the <see cref="EntityModuleMap"/> from repository conventions, so it can be regenerated
/// instead of maintained by hand:
/// <list type="bullet">
/// <item>an entity file under <c>src/&lt;Core DataAccess&gt;/Models/&lt;Domain&gt;/</c> maps to the
/// module whose slug matches the domain directory (case-insensitive), or, in a repository where
/// modules own their entities, to the module the file itself lives under when its namespace names
/// a <c>.Domain.Entities</c> namespace;</item>
/// <item>a configuration file under <c>src/&lt;Core DataAccess&gt;/Configuration/&lt;Domain&gt;/</c>
/// maps through the entity named by its <c>IEntityTypeConfiguration&lt;T&gt;</c> argument;</item>
/// <item>a module's scope is its <c>*.Tests</c> projects under <c>src/modules/&lt;slug&gt;/</c>.</item>
/// </list>
/// Anything that does not resolve - a domain with no module, a configuration whose entity lives in
/// an unmapped domain, a module without tests - is simply left out: unmapped means the conservative
/// default, so the map may be incomplete but must not be wrong.
/// </summary>
/// <remarks>
/// The core path prefixes are written literally ("src/Quirco.Cvs.DataAccess") because they describe
/// this repository's layout; a repository that keeps its entities elsewhere gets the module-owned
/// branch instead. Both branches can coexist.
/// </remarks>
public static class EntityModuleMapBuilder
{
    private const string ModelsPrefix = "src/Quirco.Cvs.DataAccess/Models/";

    private const string ConfigurationPrefix = "src/Quirco.Cvs.DataAccess/Configuration/";

    private const string ModulesPrefix = "src/modules/";

    private const string ModuleEntitiesMarker = ".Domain.Entities";

    private static readonly Regex TypeName = new(
        @"\b(?:class|record|struct|interface)\s+([A-Za-z_]\w*)",
        RegexOptions.Compiled);

    private static readonly Regex EntityTypeConfiguration = new(
        @"IEntityTypeConfiguration<\s*([A-Za-z_][\w.]*)",
        RegexOptions.Compiled);

    private static readonly string[] SkippedSegments = ["bin", "obj", ".git", ".tia", "node_modules"];

    /// <summary>Scans the repository and builds the map.</summary>
    public static (EntityModuleMap Map, EntityModuleMapStats Stats) Build(string repositoryRoot)
    {
        var root = Path.GetFullPath(repositoryRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"no such directory: {root}");
        }

        var modulesDirectory = Path.Combine(root, "src", "modules");
        var scopeBySlug = Directory.Exists(modulesDirectory)
            ? Directory.EnumerateDirectories(modulesDirectory)
                .Select(Path.GetFileName)
                .OfType<string>()
                .ToDictionary(
                    slug => slug,
                    slug => (IReadOnlySet<string>)TestProjectsFor(modulesDirectory, slug).ToHashSet(StringComparer.Ordinal),
                    StringComparer.OrdinalIgnoreCase)
            : [];

        var entries = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var entityNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var configurationCandidates = new List<(string RelativePath, string Content)>();
        var entityFilesMapped = 0;

        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relativePath.Split('/').Any(SkippedSegments.Contains))
            {
                continue;
            }

            var content = File.ReadAllText(file);

            if (relativePath.StartsWith(ConfigurationPrefix, StringComparison.Ordinal) &&
                content.Contains("IEntityTypeConfiguration<", StringComparison.Ordinal))
            {
                configurationCandidates.Add((relativePath, content));
                continue;
            }

            var scope = EntityFileScope(relativePath, content, scopeBySlug);
            if (scope is null)
            {
                continue;
            }

            entries[relativePath] = scope;
            entityFilesMapped++;
            foreach (Match match in TypeName.Matches(content))
            {
                var name = match.Groups[1].Value;
                if (!entityNames.TryGetValue(name, out var slugs))
                {
                    entityNames[name] = slugs = [];
                }

                slugs.UnionWith(scope);
            }
        }

        var unmappedConfigurations = new List<string>();
        var configFilesMapped = 0;
        foreach (var (relativePath, content) in configurationCandidates)
        {
            var scope = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in EntityTypeConfiguration.Matches(content))
            {
                var simpleName = match.Groups[1].Value.Split('.')[^1];
                if (!entityNames.TryGetValue(simpleName, out var slugs))
                {
                    // An entity the index does not hold lives in an unmapped domain (or is a type
                    // parameter in a helper signature): conservatively leave the file out.
                    scope.Clear();
                    break;
                }

                scope.UnionWith(slugs);
            }

            if (scope.Count == 0)
            {
                unmappedConfigurations.Add(relativePath);
                continue;
            }

            entries[relativePath] = scope;
            configFilesMapped++;
        }

        unmappedConfigurations.Sort(StringComparer.Ordinal);
        var stats = new EntityModuleMapStats(
            Modules: scopeBySlug.Values.Count(s => s.Count > 0),
            EntityFilesMapped: entityFilesMapped,
            ConfigFilesMapped: configFilesMapped,
            EntityNamesIndexed: entityNames.Count,
            UnmappedConfigFiles: unmappedConfigurations.Count,
            UnmappedConfigSamples: [.. unmappedConfigurations.Take(10)]);

        return (EntityModuleMap.FromEntries(entries), stats);
    }

    /// <summary>The scope an entity file contributes: its module's test projects, or null for unmapped.</summary>
    private static IReadOnlySet<string>? EntityFileScope(
        string relativePath,
        string content,
        Dictionary<string, IReadOnlySet<string>> scopeBySlug)
    {
        if (relativePath.StartsWith(ModelsPrefix, StringComparison.Ordinal))
        {
            var rest = relativePath[ModelsPrefix.Length..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0 && scopeBySlug.TryGetValue(rest[..slash], out var scope))
            {
                return scope.Count > 0 ? scope : null;
            }

            return null;
        }

        // Modules that own their entities: keyed by the file's own module, gated on a namespace
        // segment so command/query/infrastructure files in the same project stay unmapped.
        if (relativePath.StartsWith(ModulesPrefix, StringComparison.Ordinal) &&
            content.Contains(ModuleEntitiesMarker, StringComparison.Ordinal) &&
            scopeBySlug.TryGetValue(relativePath.Split('/')[2], out var moduleScope))
        {
            return moduleScope.Count > 0 ? moduleScope : null;
        }

        return null;
    }

    /// <summary>
    /// The test projects a module owns: its <c>*.Tests</c> directories, named by their project
    /// file rather than the directory, because the two can differ (<c>Quirco.Properties.Tests/</c>
    /// holding <c>Quirco.Property.Tests.csproj</c>) and selection matches the assembly name.
    /// </summary>
    private static List<string> TestProjectsFor(string modulesDirectory, string slug)
    {
        var moduleDirectory = Path.Combine(modulesDirectory, slug);
        if (!Directory.Exists(moduleDirectory))
        {
            return [];
        }

        return Directory.EnumerateDirectories(moduleDirectory)
            .Where(directory => Path.GetFileName(directory).EndsWith(".Tests", StringComparison.Ordinal))
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj")
                .Select(Path.GetFileNameWithoutExtension))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
    }
}
