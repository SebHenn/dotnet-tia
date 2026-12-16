using System.Text.Json;

namespace Tia.Core.Configuration;

/// <summary>
/// An optional narrowing of a selective run to the test projects that own the module the diff
/// touched: a JSON file mapping entity and <c>IEntityTypeConfiguration</c> files to the test
/// projects that cover them, read from the path in <see cref="EnvVar"/>.
/// </summary>
/// <remarks>
/// <para>
/// The map is a convention artifact, written once per repository by <c>dotnet tia entity-map</c>
/// (see <see cref="EntityModuleMapBuilder"/>), not something maintained by hand. Its keys are
/// repository-relative file paths; its values are test-project names.
/// </para>
/// <para>
/// The narrowing it enables is deliberately conservative: when a diff touches even one C# file the
/// map does not name - a DbContext, a handler, anything outside the entity/configuration
/// convention - the selection is left exactly as the analysis computed it. Only a diff that is
/// entirely entity-or-configuration files can narrow a run, and then only to the union of the
/// scopes those files map to. Anything the map gets wrong therefore costs nothing: the worst case
/// is the unfiltered selection the tool would have run anyway.
/// </para>
/// <para>
/// This is a probe switch: it composes with <c>TIA_SKIP_REFLECTION</c> (the flag is only read when
/// reflection seeding is already skipped), and never applies in the default mode. See
/// <c>SolutionAnalyzer.ApplyEntityModuleMap</c> for where it bites.
/// </para>
/// </remarks>
public sealed class EntityModuleMap
{
    /// <summary>The environment variable whose value is the path of the map file.</summary>
    public const string EnvVar = "TIA_ENTITY_MODULE_MAP";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly Dictionary<string, IReadOnlySet<string>> _entries;

    private EntityModuleMap(Dictionary<string, IReadOnlySet<string>> entries) => _entries = entries;

    /// <summary>How many files the map names.</summary>
    public int EntryCount => _entries.Count;

    /// <summary>
    /// Reads a map file. Returns null with a reason when the file cannot be read or parsed: the
    /// caller is expected to say so and leave the selection unfiltered, not to refuse the run -
    /// the map is an optimization, never a precondition.
    /// </summary>
    public static EntityModuleMap? Load(string path, out string? error)
    {
        error = null;
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return null;
        }

        Dictionary<string, string[]>? raw;
        try
        {
            raw = JsonSerializer.Deserialize<Dictionary<string, string[]>>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            error = $"invalid JSON: {ex.Message}";
            return null;
        }

        if (raw is null)
        {
            error = "the file holds no JSON object";
            return null;
        }

        var entries = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var (file, projects) in raw)
        {
            var scope = projects
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToHashSet(StringComparer.Ordinal);
            if (scope.Count == 0)
            {
                continue;
            }

            entries[NormalizePath(file)] = scope;
        }

        return new EntityModuleMap(entries);
    }

    /// <summary>
    /// The test projects the given changed files narrow the run to, or null when the run must not
    /// be narrowed: any changed file the map does not name, or no C# changed files at all, means
    /// the conservative default. Empty scope keys are dropped at load, so a file that maps to
    /// nothing is simply unmapped.
    /// </summary>
    public IReadOnlySet<string>? ScopeFor(IEnumerable<string> changedFiles)
    {
        HashSet<string>? scope = null;
        foreach (var file in changedFiles)
        {
            if (!_entries.TryGetValue(file, out var fileScope))
            {
                return null;
            }

            if (scope is null)
            {
                scope = [.. fileScope];
            }
            else
            {
                scope.UnionWith(fileScope);
            }
        }

        return scope;
    }

    /// <summary>Builds a map from ready entries, dropping empty scopes like <see cref="Load"/> does.</summary>
    public static EntityModuleMap FromEntries(IEnumerable<KeyValuePair<string, IReadOnlySet<string>>> entries)
    {
        var dictionary = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var (file, scope) in entries)
        {
            if (scope.Count > 0)
            {
                dictionary[NormalizePath(file)] = scope;
            }
        }

        return new EntityModuleMap(dictionary);
    }

    /// <summary>The map as the JSON <c>entity-map</c> writes: keys and scope members sorted, so regenerating is diff-stable.</summary>
    public string ToJson() =>
        JsonSerializer.Serialize(
            _entries
                .OrderBy(e => e.Key, StringComparer.Ordinal)
                .ToDictionary(
                    e => e.Key,
                    e => e.Value.OrderBy(p => p, StringComparer.Ordinal).ToArray()),
            WriteOptions);

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
