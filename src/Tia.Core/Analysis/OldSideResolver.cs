using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tia.Core.Diff;
using Tia.Core.Model;

namespace Tia.Core.Analysis;

/// <summary>
/// Resolves the *base* revision of a changed file against the current compilation.
/// </summary>
/// <remarks>
/// A selection built only from the new tree silently misses deletions, and deletions are not a
/// corner case: removing an override makes callers run the base implementation, and removing an
/// interface implementation redirects dispatch - in both cases every caller still compiles and
/// nothing in the new tree marks the change.
///
/// The old tree cannot be bound to a semantic model (the compilation holds the new code), so
/// declarations are matched by name path instead. A member that no longer exists widens to its
/// declaring type; a type that no longer exists widens to the whole project, and so does a
/// changed top-level statement or assembly attribute, which no declaration owns on either side.
/// </remarks>
public sealed class OldSideResolver(SourceTypeIndex typeIndex)
{
    public SymbolChangeSet Resolve(
        string oldFileContent,
        IReadOnlyList<LineRange> changedLines,
        string projectName,
        string displayPath,
        string? newFileContent = null,
        CSharpParseOptions? parseOptions = null,
        CancellationToken cancellationToken = default)
    {
        var result = new SymbolChangeSet();
        if (changedLines.Count == 0)
        {
            return result;
        }

        // With the symbols the project compiles under, when they are known: a member inside
        // `#if RELEASE` is disabled text to a parse without them, never a node, so a rename or a
        // deleted file there matched nothing and the callers were not reached (T1). The old side is
        // read under the project file as it stands, which a selective analysis can rely on for the
        // reason `OldSideResolver`'s callers give: a changed build file runs everything.
        var tree = CSharpSyntaxTree.ParseText(oldFileContent, parseOptions, path: displayPath, cancellationToken: cancellationToken);
        var root = tree.GetRoot(cancellationToken);

        var members = new List<(SyntaxNode Node, string Name, LineRange Lines)>();
        var types = new List<(SyntaxNode Node, LineRange Lines)>();
        // The old file is parsed with no symbols too: a member inside one of its #if blocks is
        // disabled text, never a node, so a neighbour's unchanged header could vouch for a member
        // the old side cannot see. With directives on either side no header comparison is made.
        var newHeaders = newFileContent is null || HasConditional(root) ? null : HeadersOf(newFileContent, parseOptions, cancellationToken);
        var newInitialized = newFileContent is null || HasConditional(root) ? null : InitializedMembersOf(newFileContent, parseOptions, cancellationToken);

        foreach (var node in root.DescendantNodesAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (node)
            {
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    types.Add((node, ChangedSymbolResolver.Span(tree, node)));
                    break;

                case MethodDeclarationSyntax method:
                    members.Add((node, method.Identifier.ValueText, ChangedSymbolResolver.Span(tree, node)));
                    break;

                case PropertyDeclarationSyntax property:
                    members.Add((node, property.Identifier.ValueText, ChangedSymbolResolver.Span(tree, node)));
                    break;

                case EventDeclarationSyntax @event:
                    members.Add((node, @event.Identifier.ValueText, ChangedSymbolResolver.Span(tree, node)));
                    break;

                case EnumMemberDeclarationSyntax enumMember:
                    members.Add((node, enumMember.Identifier.ValueText, ChangedSymbolResolver.Span(tree, node)));
                    break;

                // No name in the graph matches these (`Item`, `op_*`, `Finalize`), so the lookup falls
                // back to the declaring type, which is the right answer for a changed or deleted one.
                case IndexerDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or DestructorDeclarationSyntax:
                    members.Add((node, "<" + node.Kind() + ">", ChangedSymbolResolver.Span(tree, node)));
                    break;

                case ConstructorDeclarationSyntax ctor:
                    members.Add((node, ctor.Identifier.ValueText, ChangedSymbolResolver.Span(tree, node)));
                    break;

                case VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field } variable:
                    members.Add((node, variable.Identifier.ValueText, ChangedSymbolResolver.Span(tree, field)));
                    break;
            }
        }

        // Members first, then types, exactly as on the new side: a change inside a method belongs
        // to that method, not to every member of the enclosing type.
        foreach (var range in changedLines)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Whatever else the range touched. A removed top-level statement or assembly attribute
            // leaves nothing in the new tree to find, and a deleted Program.cs or AssemblyInfo.cs
            // has no new tree at all. The detail matches the new side's, so a modification that
            // both sides see is reported once.
            UnownedCode.WidenIfTouched(root, range, projectName, displayPath, result, cancellationToken);

            var matchedMember = false;

            foreach (var (node, name, lines) in members)
            {
                if (!lines.Intersects(range))
                {
                    continue;
                }

                matchedMember = matchedMember || !IsFallbackKind(node);
                var possiblyDeleted = HeaderOf(oldFileContent, node) is { } oldHeader &&
                                      range.Intersects(HeaderLines(tree, node, lines)) &&
                                      newHeaders?.Contains(Qualified(node, oldHeader)) != true;

                // An initializer runs in the constructors, which is where the graph connects it to
                // whoever creates the type. One that is gone from the new file has no edge left to
                // follow, so the type stands for it: a superset, since the type fans out to every
                // member and so to its constructors' callers.
                var lostInitializer = HasInitializer(node) && newInitialized?.Contains(Qualified(node, InitializerMarker + KindOf(node) + name)) != true;
                ResolveMember(node, name, possiblyDeleted || lostInitializer, result, projectName, displayPath);
            }

            foreach (var (node, lines) in types)
            {
                // A range that also touches a type's own header (`class D` becoming `class D : B`)
                // changes what its members bind to, whichever member it matched.
                if (lines.Intersects(range) && (!matchedMember || range.Intersects(TypeHeaderLines(tree, node, lines))))
                {
                    ResolveType(node, result, projectName, displayPath);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The lines of a member that say what it is - attributes, modifiers, type, name, parameters,
    /// constraints - as opposed to what it does. Editing them changes which member callers bind to;
    /// editing the body does not. A member whose body is on the header line has only header lines.
    /// </summary>
    private static LineRange HeaderLines(SyntaxTree tree, SyntaxNode node, LineRange lines)
    {
        var bodyStart = node switch
        {
            BaseMethodDeclarationSyntax method => method.Body?.OpenBraceToken ?? method.ExpressionBody?.ArrowToken,
            PropertyDeclarationSyntax property => property.AccessorList?.OpenBraceToken ?? property.ExpressionBody?.ArrowToken,
            IndexerDeclarationSyntax indexer => indexer.AccessorList?.OpenBraceToken ?? indexer.ExpressionBody?.ArrowToken,
            _ => null,
        };

        return bodyStart is { } token
            ? new LineRange(lines.Start, Math.Max(lines.Start, tree.GetLineSpan(token.Span).StartLinePosition.Line + 1))
            : lines;
    }

    private static LineRange TypeHeaderLines(SyntaxTree tree, SyntaxNode node, LineRange lines) =>
        node is BaseTypeDeclarationSyntax { OpenBraceToken.RawKind: not 0 } type
            ? new LineRange(lines.Start, Math.Max(lines.Start, tree.GetLineSpan(type.OpenBraceToken.Span).StartLinePosition.Line + 1))
            : lines;

    /// <summary>The kinds whose graph name no syntax name matches, so they resolve to their type.</summary>
    private static bool IsFallbackKind(SyntaxNode node) =>
        node is IndexerDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or DestructorDeclarationSyntax;

    /// <summary>
    /// The declaration up to its body, whitespace collapsed: modifiers, attributes, type, name and
    /// parameters. Null for a member with no body to cut at (a field, an enum member), whose
    /// declaration has no overloads to be confused with and falls back to its type when removed.
    /// </summary>
    private static string? HeaderOf(string content, SyntaxNode node)
    {
        var bodyStart = node switch
        {
            BaseMethodDeclarationSyntax method => method.Body?.OpenBraceToken ?? method.ExpressionBody?.ArrowToken,
            PropertyDeclarationSyntax property => property.AccessorList?.OpenBraceToken ?? property.ExpressionBody?.ArrowToken,
            IndexerDeclarationSyntax indexer => indexer.AccessorList?.OpenBraceToken ?? indexer.ExpressionBody?.ArrowToken,
            _ => null,
        };

        // An interface, abstract, extern or partial method has no body to cut at; its header is the
        // declaration up to the semicolon. They overload like any other method.
        var end = bodyStart is { } token && token.SpanStart >= node.SpanStart
            ? token.SpanStart
            : node is MethodDeclarationSyntax { SemicolonToken.RawKind: not 0 } bodyless ? bodyless.SemicolonToken.SpanStart : -1;
        if (end < 0)
        {
            return null;
        }

        var builder = new StringBuilder();
        var space = false;
        foreach (var character in content.AsSpan(node.SpanStart, end - node.SpanStart))
        {
            if (char.IsWhiteSpace(character))
            {
                space = builder.Length > 0;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private static bool HasConditional(SyntaxNode root) =>
        root.DescendantTrivia().Any(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia));

    /// <summary>
    /// The header qualified by its enclosing namespaces and types, each with its type-parameter count: `Box` and
    /// `Box&lt;T&gt;` are different types that a path of names alone would merge.
    /// </summary>
    private static string Qualified(SyntaxNode node, string header)
    {
        var builder = new StringBuilder();
        for (var ancestor = node.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            switch (ancestor)
            {
                case BaseTypeDeclarationSyntax type:
                    builder.Insert(0, type.Identifier.ValueText + "`" + ((type as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0) + "/");
                    break;
                case BaseNamespaceDeclarationSyntax @namespace:
                    builder.Insert(0, @namespace.Name + "/");
                    break;
            }
        }

        return builder.Append('|').Append(header).ToString();
    }

    private const string InitializerMarker = "initializer:";

    /// <summary>
    /// A field, event or property with an initializer. A local variable is not one: it runs in its
    /// method, and a local sharing a field's name must not vouch for the field.
    /// </summary>
    private static bool HasInitializer(SyntaxNode node) =>
        node is VariableDeclaratorSyntax { Initializer: not null, Parent.Parent: BaseFieldDeclarationSyntax } or
            PropertyDeclarationSyntax { Initializer: not null };

    /// <summary>
    /// Whether the initializer runs in the static constructor or in the instance constructors. An
    /// initializer that moves from one to the other has lost the edge it had, so the kind is part
    /// of what has to be found again on the new side.
    /// </summary>
    private static string KindOf(SyntaxNode node)
    {
        var modifiers = node switch
        {
            VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field } => field.Modifiers,
            PropertyDeclarationSyntax property => property.Modifiers,
            _ => default,
        };

        return modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword)) ? "static:" : "instance:";
    }

    /// <summary>
    /// Every field, event and property of the new file that has an initializer, by the type it is in.
    /// Null when the file has conditional directives, which makes every old initializer count as lost.
    /// </summary>
    private static HashSet<string>? InitializedMembersOf(string content, CSharpParseOptions? parseOptions, CancellationToken cancellationToken)
    {
        var root = CSharpSyntaxTree.ParseText(content, parseOptions, cancellationToken: cancellationToken).GetRoot(cancellationToken);
        if (HasConditional(root))
        {
            return null;
        }

        var initialized = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes().Where(HasInitializer))
        {
            // A constant is folded into its users and never initialised at run time, so it carries
            // no edge to a constructor: `static int S = Make();` becoming `const int S = 1;` has
            // lost its initializer for this purpose.
            if (node is VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } &&
                field.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.ConstKeyword)))
            {
                continue;
            }

            var name = node switch
            {
                VariableDeclaratorSyntax variable => variable.Identifier.ValueText,
                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                _ => null,
            };

            if (name is not null && node.FirstAncestorOrSelf<BaseTypeDeclarationSyntax>() is not null)
            {
                initialized.Add(Qualified(node, InitializerMarker + KindOf(node) + name));
            }
        }

        return initialized;
    }

    /// <summary>
    /// The headers of every member in the new file, keyed by the type they are in. An old member
    /// whose header is still there, in the same type, has not been replaced by something else.
    /// </summary>
    private static HashSet<string>? HeadersOf(string content, CSharpParseOptions? parseOptions, CancellationToken cancellationToken)
    {
        var headers = new HashSet<string>(StringComparer.Ordinal);
        var root = CSharpSyntaxTree.ParseText(content, parseOptions, cancellationToken: cancellationToken).GetRoot(cancellationToken);

        // Parsed with no symbols defined, so a header the project compiles out would read as still
        // there. With conditional directives in the file there is nothing safe to say: null makes
        // the caller treat every touched header as changed, which is a superset.
        if (HasConditional(root))
        {
            return null;
        }

        foreach (var node in root.DescendantNodes().Where(n => n is MethodDeclarationSyntax or PropertyDeclarationSyntax))
        {
            if (node.FirstAncestorOrSelf<BaseTypeDeclarationSyntax>() is not null && HeaderOf(content, node) is { } header)
            {
                headers.Add(Qualified(node, header));
            }
        }

        return headers;
    }

    private void ResolveMember(SyntaxNode node, string name, bool possiblyDeleted, SymbolChangeSet result, string projectName, string displayPath)
    {
        var owningType = node.FirstAncestorOrSelf<BaseTypeDeclarationSyntax>();
        if (owningType is null)
        {
            return;
        }

        foreach (var typeKey in Resolve(owningType, result, projectName, displayPath))
        {
            var matches = typeIndex.FindMembers(typeKey, name);
            if (matches.Count == 0)
            {
                // The member was deleted or renamed. Its former dependents are reachable through
                // the declaring type, whose node fans out to every member.
                result.Add(typeKey);
                continue;
            }

            // Overloads are indistinguishable without binding, so all of them are marked.
            foreach (var match in matches)
            {
                result.Add(match);
            }

            // A superset, so it cannot cause a miss: the declaring type fans out to every member,
            // which reaches the callers of a sibling that was deleted rather than edited.
            if (possiblyDeleted)
            {
                result.Add(typeKey);
            }
        }
    }

    private void ResolveType(SyntaxNode node, SymbolChangeSet result, string projectName, string displayPath)
    {
        foreach (var typeKey in Resolve(node, result, projectName, displayPath))
        {
            result.Add(typeKey);
        }
    }

    private IReadOnlyList<string> Resolve(SyntaxNode typeDeclaration, SymbolChangeSet result, string projectName, string displayPath)
    {
        var typePath = BuildTypePath(typeDeclaration);
        var resolved = typeIndex.FindTypes(typePath);

        if (resolved.Count == 0)
        {
            // The type is gone from the current revision, so nothing can be matched against it.
            // Whatever used to depend on it is unknowable at symbol granularity.
            result.AddProjectWide(projectName, ProjectWideCause.DeletedType,
                $"{typePath} existed at the base revision but not at HEAD ({displayPath})");
        }

        return resolved;
    }

    internal static string BuildTypePath(SyntaxNode typeDeclaration)
    {
        var names = new List<string>();

        for (var node = typeDeclaration; node is not null; node = node.Parent)
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax type:
                    names.Insert(0, type.Identifier.ValueText);
                    break;

                case DelegateDeclarationSyntax del:
                    names.Insert(0, del.Identifier.ValueText);
                    break;

                case BaseNamespaceDeclarationSyntax ns:
                    names.Insert(0, ns.Name.ToString());
                    break;
            }
        }

        return string.Join('.', names);
    }
}

/// <summary>
/// Name-path lookup over one project's types, used to bind old-revision declarations onto current
/// symbols. Generic arity is ignored: without binding, the old tree cannot be matched on arity
/// reliably, and over-matching here is safe.
/// </summary>
/// <remarks>
/// Built from the graph rather than from a compilation. The graph holds a node for every type and
/// every member the project declares, and both a type's name path and a member's simple name can
/// be read straight back out of the key - so binding the old side no longer needs the project
/// parsed. It used to, and on a warm run producing that compilation was most of what change
/// resolution cost.
/// </remarks>
public sealed class SourceTypeIndex
{
    private readonly Dictionary<string, List<string>> _typesByPath = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Dictionary<string, List<string>>> _membersByType = new(StringComparer.Ordinal);

    /// <summary>Indexes the types one project declared.</summary>
    public static SourceTypeIndex FromGraph(ImpactGraph graph, string projectName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var index = new SourceTypeIndex();

        foreach (var node in graph.Nodes.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (node.Kind != SymbolNodeKind.Type || !string.Equals(node.ProjectName, projectName, StringComparison.Ordinal))
            {
                continue;
            }

            var path = SymbolKeys.TypePathOf(node.Key);
            if (path is null)
            {
                continue;
            }

            if (!index._typesByPath.TryGetValue(path, out var list))
            {
                list = [];
                index._typesByPath[path] = list;
            }

            list.Add(node.Key);

            var byName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var memberKey in graph.MembersOfType(node.Key))
            {
                if (SymbolKeys.SimpleNameOf(memberKey) is not { } name)
                {
                    continue;
                }

                if (!byName.TryGetValue(name, out var members))
                {
                    members = [];
                    byName[name] = members;
                }

                members.Add(memberKey);
            }

            index._membersByType[node.Key] = byName;
        }

        // Ordinal so that two types sharing a name path - the same name at two arities - are
        // reported in the same order on every run rather than in whatever order the graph
        // enumerated them.
        foreach (var list in index._typesByPath.Values)
        {
            list.Sort(StringComparer.Ordinal);
        }

        return index;
    }

    /// <summary>Every type declared at this dotted name path, arity ignored.</summary>
    public IReadOnlyList<string> FindTypes(string path) =>
        _typesByPath.TryGetValue(path, out var list) ? list : [];

    /// <summary>That type's own members with this simple name. Inherited members are not its own.</summary>
    public IReadOnlyList<string> FindMembers(string typeKey, string name) =>
        _membersByType.TryGetValue(typeKey, out var byName) && byName.TryGetValue(name, out var members)
            ? members
            : [];
}
