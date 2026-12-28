namespace Tia.Core.Model;

public enum SymbolNodeKind
{
    Type,
    Method,
    Property,
    Event,
    Field,
    Other,
}

[Flags]
public enum EdgeKind
{
    None = 0,

    /// <summary>Plain reference: an invocation, member access, object creation or identifier.</summary>
    Reference = 1,

    /// <summary>Interface member to an implementation of it. Followed downward.</summary>
    InterfaceToImplementation = 2,

    /// <summary>Virtual or abstract member to an override of it. Followed downward.</summary>
    VirtualToOverride = 4,

    /// <summary>An implementation to the interface member it implements. Followed upward.</summary>
    ImplementationToInterface = 256,

    /// <summary>An override to the member it overrides. Followed upward.</summary>
    OverrideToVirtual = 512,

    /// <summary>Base type or implemented interface to the deriving type.</summary>
    Derived = 8,

    /// <summary>Fixture plumbing (constructors, setup, class fixtures) to the tests it serves.</summary>
    Fixture = 16,

    /// <summary>A type to the members it declares. Followed when the type itself is impacted.</summary>
    Containment = 32,

    /// <summary>An attribute class to the symbol it annotates.</summary>
    Attribute = 64,

    /// <summary>
    /// A handler's member to the request type that selects it. Followed only when nothing in the
    /// solution names the handler, because then a container resolving it is the only explanation
    /// for how it ever runs.
    /// </summary>
    DispatchByRequest = 128,

    /// <summary>
    /// An endpoint's member to a member that names its route. Followed under the same guard as
    /// <see cref="DispatchByRequest"/>: only when nothing in the solution names the endpoint's
    /// type, because then a framework matching the route is the only explanation for how it runs.
    /// </summary>
    DispatchByRoute = 1024,

    /// <summary>
    /// An overload of a test method to the test reported under the same name. Runners report
    /// overloads as one test and filters cannot tell them apart, so discovery keeps one entry per
    /// name - and anything that reaches any overload has to reach that entry.
    /// </summary>
    SharedTestName = 2048,

    /// <summary>
    /// A member reachable by dispatch from outside the solution - an override of a BCL virtual, an
    /// implementation of a BCL interface - to its type's dispatch hub, and from the hub to every
    /// member that hands an instance of the type to code outside the solution. The BCL can only
    /// call into an instance it was given.
    /// </summary>
    ExternalDispatch = 4096,

    /// <summary>
    /// A constructor, or a lifecycle method such as <c>InitializeAsync</c>, that nothing in the
    /// solution calls, to whatever names its type (#40). A container or a test framework creates
    /// the instance, so the registration or the fixture declaration is how that code runs. Never
    /// stored in the graph: the walk follows it, and records it only to explain a path.
    /// </summary>
    Construction = 8192,

    /// <summary>
    /// What runs inside a constructor without being written in it: a field, property or event with
    /// an initializer to the constructors that run it, and a base constructor to a derived one that
    /// calls it implicitly. What an initializer calls is recorded against the member, and only a
    /// read of the member depends on it; the constructor is what runs it, so whoever creates the
    /// type has to follow. Not a caller: it does not count against a constructor being reached only
    /// by a framework.
    /// </summary>
    InitializerRuns = 16384,
}

public sealed record SymbolNode
{
    public required string Key { get; init; }

    public required string DisplayName { get; init; }

    public required SymbolNodeKind Kind { get; init; }

    public required string ProjectName { get; init; }

    public string? ContainingTypeKey { get; init; }

    /// <summary>A file that declares this symbol. Partial members have several; one is enough
    /// for the reflection widening check and for <c>explain</c>.</summary>
    public string? FilePath { get; init; }

    /// <summary>
    /// The 1-based line its declaration starts on in <see cref="FilePath"/>, or 0 when unknown.
    /// What an annotation on a pull request's diff points at (#92).
    /// </summary>
    public int Line { get; init; }
}

/// <summary>
/// The reverse reference graph. Edges point from a symbol to the symbols that would have to be
/// re-examined if it changed, so impact analysis is a plain forward traversal of this graph.
/// </summary>
public sealed class ImpactGraph
{
    private readonly Dictionary<string, SymbolNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, EdgeKind>> _dependents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _typeMembers = new(StringComparer.Ordinal);

    public int NodeCount => _nodes.Count;

    public int TypeCount => _nodes.Values.Count(n => n.Kind == SymbolNodeKind.Type);

    public int EdgeCount
    {
        get
        {
            var total = 0;
            foreach (var entry in _dependents)
            {
                total += entry.Value.Count;
            }

            return total;
        }
    }

    public IReadOnlyDictionary<string, SymbolNode> Nodes => _nodes;

    public IEnumerable<(string From, string To, EdgeKind Kind)> Edges
    {
        get
        {
            foreach (var (from, dependents) in _dependents)
            {
                foreach (var (to, kind) in dependents)
                {
                    yield return (from, to, kind);
                }
            }
        }
    }

    public SymbolNode? TryGetNode(string key) => _nodes.GetValueOrDefault(key);

    public void AddNode(SymbolNode node)
    {
        if (_nodes.TryGetValue(node.Key, out var existing))
        {
            if (existing.FilePath is null && node.FilePath is not null)
            {
                _nodes[node.Key] = existing with { FilePath = node.FilePath, Line = node.Line };
            }
        }
        else
        {
            _nodes[node.Key] = node;
        }

        if (node.ContainingTypeKey is { } typeKey)
        {
            if (!_typeMembers.TryGetValue(typeKey, out var members))
            {
                members = new HashSet<string>(StringComparer.Ordinal);
                _typeMembers[typeKey] = members;
            }

            members.Add(node.Key);
        }
    }

    public void AddEdge(string referenced, string dependent, EdgeKind kind)
    {
        if (referenced.Length == 0 || dependent.Length == 0 || string.Equals(referenced, dependent, StringComparison.Ordinal))
        {
            return;
        }

        if (!_dependents.TryGetValue(referenced, out var map))
        {
            map = new Dictionary<string, EdgeKind>(StringComparer.Ordinal);
            _dependents[referenced] = map;
        }

        map[dependent] = map.TryGetValue(dependent, out var existing) ? existing | kind : kind;
    }

    public IReadOnlyDictionary<string, EdgeKind> DependentsOf(string key) =>
        _dependents.TryGetValue(key, out var map) ? map : EmptyEdges;

    public IReadOnlyCollection<string> MembersOfType(string typeKey) =>
        _typeMembers.TryGetValue(typeKey, out var members) ? members : [];

    /// <summary>Folds another graph (typically one project's fragment) into this one.</summary>
    public void Merge(ImpactGraph other)
    {
        foreach (var node in other._nodes.Values)
        {
            AddNode(node);
        }

        foreach (var (referenced, dependents) in other._dependents)
        {
            foreach (var (dependent, kind) in dependents)
            {
                AddEdge(referenced, dependent, kind);
            }
        }

        foreach (var (typeKey, members) in other._typeMembers)
        {
            if (!_typeMembers.TryGetValue(typeKey, out var existing))
            {
                _typeMembers[typeKey] = [.. members];
            }
            else
            {
                existing.UnionWith(members);
            }
        }
    }

    private static readonly Dictionary<string, EdgeKind> EmptyEdges = new(StringComparer.Ordinal);
}
