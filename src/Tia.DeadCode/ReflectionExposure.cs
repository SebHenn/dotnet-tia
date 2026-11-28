using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tia.Core.Analysis;
using Tia.Core.Model;

namespace Tia.DeadCode;

/// <summary>
/// Types a library can reach by reflection although no source line calls them: the type handed to
/// <c>CreateMap&lt;Source, Dest&gt;()</c>, <c>AddSingleton&lt;T&gt;()</c> or <c>typeof(T)</c>, and a type
/// that derives from a class outside the solution, which an assembly scan can instantiate.
/// </summary>
/// <remarks>
/// This only lowers a finding's confidence, it never adds or removes one, so it cannot make the
/// report claim more. A mapper reads members by name (<c>GetValue1()</c> is the source of
/// <c>Value1</c>), a serializer reads every property, a container constructs what it was asked for:
/// deleting such a member compiles and fails a test. The set is deliberately wide: a type handed to
/// any generic method counts, because telling a reflecting method from a plain one needs the
/// method's body, which is outside the solution.
/// </remarks>
public static class ReflectionExposure
{
    public const string TypeArgumentReason = "its type is passed as a type argument or to typeof, so a library may use its members by reflection";

    public const string ReachableReason = "it is a base, interface, nested or member type of a type passed as a type argument or to typeof, so a library may read it by reflection";

    public const string ExternalBaseReason = "it derives from a class in another assembly, which a framework may find by scanning this one";

    /// <returns>The key of each exposed type, with the reason.</returns>
    public static IReadOnlyDictionary<string, string> Of(Compilation compilation, CancellationToken cancellationToken = default)
    {
        var exposed = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (node)
                {
                    case TypeOfExpressionSyntax typeOf:
                        Add(exposed, model.GetTypeInfo(typeOf.Type, cancellationToken).Type, TypeArgumentReason);
                        break;
                    case GenericNameSyntax generic when model.GetSymbolInfo(generic, cancellationToken).Symbol is IMethodSymbol method:
                        foreach (var argument in method.TypeArguments)
                        {
                            Add(exposed, argument, TypeArgumentReason);
                        }

                        // `mapper.Map<Dest>(source)`: the value handed over is read as reflectively as
                        // the type argument is.
                        var invocation = generic.Parent switch
                        {
                            InvocationExpressionSyntax direct => direct,
                            MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax viaMember } access when access.Name == generic => viaMember,
                            _ => null,
                        };
                        foreach (var argument in invocation?.ArgumentList.Arguments ?? default)
                        {
                            Add(exposed, model.GetTypeInfo(argument.Expression, cancellationToken).Type, TypeArgumentReason);
                        }

                        break;
                }
            }
        }

        // What a library reads through an exposed type: its bases and interfaces, and the type of each
        // property, field and method result, because a mapper or serializer follows them. Closed
        // transitively; only types declared in source matter, as nothing else is a finding.
        var pending = new Queue<ITypeSymbol>();
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            if (SymbolKeys.For(SymbolKeys.Normalize(type)) is { } typeKey && exposed.ContainsKey(typeKey))
            {
                pending.Enqueue(type);
            }
        }

        var visited = new HashSet<string>(exposed.Keys, StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var type = pending.Dequeue();
            var related = new List<ITypeSymbol>();
            if (type.BaseType is { } baseOf)
            {
                related.Add(baseOf);
            }

            related.AddRange(type.Interfaces);
            related.AddRange(type.GetTypeMembers());
            foreach (var member in type.GetMembers())
            {
                switch (member)
                {
                    case IPropertySymbol property:
                        related.Add(property.Type);
                        break;
                    case IFieldSymbol field:
                        related.Add(field.Type);
                        break;
                    case IMethodSymbol { MethodKind: MethodKind.Ordinary } method:
                        related.Add(method.ReturnType);
                        break;
                }
            }

            foreach (var next in related.SelectMany(Flatten))
            {
                if (next.Locations.Any(location => location.IsInSource) &&
                    SymbolKeys.For(SymbolKeys.Normalize(next)) is { } key &&
                    exposed.TryAdd(key, ReachableReason))
                {
                    pending.Enqueue(next);
                }
            }
        }

        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                if (baseType.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum
                        or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate)
                {
                    break;
                }

                if (!SymbolEqualityComparer.Default.Equals(baseType.ContainingAssembly, type.ContainingAssembly))
                {
                    Add(exposed, type, ExternalBaseReason);
                    break;
                }
            }
        }

        return exposed;
    }

    private static IEnumerable<INamedTypeSymbol> Flatten(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                foreach (var inner in Flatten(array.ElementType))
                {
                    yield return inner;
                }

                break;
            case INamedTypeSymbol named:
                yield return named;
                foreach (var argument in named.TypeArguments)
                {
                    foreach (var inner in Flatten(argument))
                    {
                        yield return inner;
                    }
                }

                break;
        }
    }

    private static void Add(Dictionary<string, string> exposed, ITypeSymbol? type, string reason)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                Add(exposed, array.ElementType, reason);
                break;
            case INamedTypeSymbol named:
                if (SymbolKeys.For(SymbolKeys.Normalize(named)) is { } key)
                {
                    exposed.TryAdd(key, reason);
                }

                foreach (var argument in named.TypeArguments)
                {
                    Add(exposed, argument, reason);
                }

                break;
        }
    }
}
