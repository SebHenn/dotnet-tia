using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tia.Core.Analysis;
using Tia.Core.Model;

namespace Tia.DeadCode;

/// <summary>
/// What one compilation keeps alive without anything in the solution referring to it.
/// </summary>
/// <remarks>
/// Read from the compilation rather than the graph, because none of it is a reference between two
/// symbols: an assembly-level attribute has no symbol it is applied to, and a public member's
/// callers are in assemblies that have not been written yet.
/// </remarks>
public static class CompilationRoots
{
    /// <summary>
    /// Whatever an assembly- or module-level attribute names: the attribute, the constructor it
    /// runs, and every type handed to it with <c>typeof</c>. A framework reads those to find the
    /// type it should start - <c>[assembly: AvaloniaTestApplication(typeof(TestApp))]</c>.
    /// </summary>
    public static IEnumerable<string> AssemblyAttributes(Compilation compilation)
    {
        var attributes = compilation.Assembly.GetAttributes()
            .Concat(compilation.Assembly.Modules.SelectMany(module => module.GetAttributes()));

        foreach (var attribute in attributes)
        {
            if (SymbolKeys.For(attribute.AttributeClass) is { } attributeKey)
            {
                yield return attributeKey;
            }

            if (SymbolKeys.For(attribute.AttributeConstructor) is { } constructorKey)
            {
                yield return constructorKey;
            }

            var arguments = attribute.ConstructorArguments.Concat(attribute.NamedArguments.Select(named => named.Value));
            foreach (var type in arguments.SelectMany(TypesIn))
            {
                if (SymbolKeys.For(type) is { } typeKey)
                {
                    yield return typeKey;
                }
            }
        }

        // The arguments above are what the compiler computed, and a constant is folded:
        // `"Friend" + Properties.AssemblyInfo.PublicKeySuffix` arrives as one string and the type
        // that supplied it is gone. The syntax still names it, so every symbol an assembly- or
        // module-level attribute mentions is rooted, with the type that declares it. Rooting more
        // than needed only hides a finding; it cannot report live code.
        foreach (var tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = null;
            foreach (var list in tree.GetRoot().DescendantNodes().OfType<AttributeListSyntax>()
                .Where(list => list.Target?.Identifier.Kind() is SyntaxKind.AssemblyKeyword or SyntaxKind.ModuleKeyword))
            {
                model ??= compilation.GetSemanticModel(tree);
                foreach (var name in list.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (model.GetSymbolInfo(name).Symbol is not { } symbol)
                    {
                        continue;
                    }

                    if (SymbolKeys.For(SymbolKeys.Normalize(symbol)) is { } key)
                    {
                        yield return key;
                    }

                    if (symbol.ContainingType is { } owner && SymbolKeys.For(SymbolKeys.Normalize(owner)) is { } ownerKey)
                    {
                        yield return ownerKey;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Operators the language only lets a type declare as a pair: <c>==</c> with <c>!=</c>,
    /// <c>&lt;</c> with <c>&gt;</c>, <c>&lt;=</c> with <c>&gt;=</c>, and <c>true</c> with <c>false</c>.
    /// </summary>
    /// <remarks>
    /// Deleting one half is error CS0216/CS0218 whatever its callers do, so it is never a finding
    /// to act on. Rooted whether or not the type is live: a dead type keeps its members out of the
    /// findings anyway, and rooting both halves of a dead pair only hides a finding.
    /// </remarks>
    public static IEnumerable<string> PairedOperators(Compilation compilation, CancellationToken cancellationToken = default)
    {
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.MethodKind == MethodKind.UserDefinedOperator &&
                    method.Name is "op_Equality" or "op_Inequality" or "op_LessThan" or "op_GreaterThan"
                        or "op_LessThanOrEqual" or "op_GreaterThanOrEqual" or "op_True" or "op_False" &&
                    method.Locations.Any(location => location.IsInSource) &&
                    SymbolKeys.For(SymbolKeys.Normalize(method)) is { } key)
                {
                    yield return key;
                }
            }
        }
    }

    /// <summary>
    /// Partial method declarations whose implementation is written in another file - usually a
    /// source generator's output - which is not part of what a finding could delete.
    /// </summary>
    /// <remarks>
    /// A generator emits the implementation against this declaration, so deleting the declaration
    /// leaves the generated half with nothing to implement (CS0759) whether or not any caller is
    /// left. Rooting it can only hide a finding, never add one. An implementation in the same file
    /// is deleted together with its declaration by the fixer, so it is not rooted.
    /// </remarks>
    public static IEnumerable<string> PartialMethodDeclarations(Compilation compilation, CancellationToken cancellationToken = default)
    {
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.PartialImplementationPart is { } implementation &&
                    method.Locations.FirstOrDefault(location => location.IsInSource) is { SourceTree: { } declared } &&
                    implementation.Locations.Any(location => location.SourceTree != declared) &&
                    SymbolKeys.For(SymbolKeys.Normalize(method)) is { } key)
                {
                    yield return key;
                }
            }
        }
    }

    /// <summary>
    /// Types a test runner finds by reading their attribute, with nothing in the source naming them:
    /// xUnit's <c>[CollectionDefinition]</c> and NUnit's <c>[SetUpFixture]</c>.
    /// </summary>
    /// <remarks>
    /// Deleting a collection definition compiles until a test class asks for its fixture, and then
    /// xUnit1041 stops the build; deleting a set-up fixture compiles and silently drops the set-up.
    /// Rooting a type can only hide a finding, never add one.
    /// </remarks>
    public static IEnumerable<string> ReflectionDiscoveredTypes(Compilation compilation, CancellationToken cancellationToken = default)
    {
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            if (type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() is
                    "Xunit.CollectionDefinitionAttribute" or "NUnit.Framework.SetUpFixtureAttribute") &&
                SymbolKeys.For(SymbolKeys.Normalize(type)) is { } key)
            {
                yield return key;
            }
        }
    }

    private static readonly HashSet<string> RuntimeCalled = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.ModuleInitializerAttribute",
        "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
        "Microsoft.JSInterop.JSInvokableAttribute",
    };

    private static readonly HashSet<string> DeclaredUsed = new(StringComparer.Ordinal)
    {
        "JetBrains.Annotations.UsedImplicitlyAttribute",
        "JetBrains.Annotations.PublicAPIAttribute",
    };

    /// <summary>
    /// What an annotation says something outside the source will use: a module initializer the
    /// runtime runs, a method native code or JavaScript calls, a member or type the author marked
    /// <c>[UsedImplicitly]</c> or <c>[PublicAPI]</c>, and what <c>[DynamicDependency]</c> and
    /// <c>[UnsafeAccessor]</c> name by string.
    /// </summary>
    /// <remarks>
    /// Without these, a <c>[ModuleInitializer]</c> in an application has no caller and is reported
    /// - and <c>fix</c> deletes it: the build passes and the start-up code is gone. Every root here
    /// can only hide a finding, never add one, so a target resolved too widely (every member of the
    /// type a dependency names, every overload of a name) costs a missed cleanup and nothing else.
    /// An attribute is read by its full name, so a project that declares its own
    /// <c>UsedImplicitlyAttribute</c> in another namespace is not mistaken for ReSharper's.
    /// </remarks>
    public static IEnumerable<string> AnnotatedRoots(Compilation compilation, CancellationToken cancellationToken = default)
    {
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            foreach (var key in AnnotatedIn(type, compilation))
            {
                yield return key;
            }

            foreach (var member in type.GetMembers())
            {
                if (member is INamedTypeSymbol)
                {
                    continue;
                }

                foreach (var key in AnnotatedIn(member, compilation))
                {
                    yield return key;
                }

                // `[UsedImplicitly]` on a type reaches what it declares, as ReSharper reads it.
                if (type.GetAttributes().Any(a => DeclaredUsed.Contains(Name(a))) && SymbolKeys.For(SymbolKeys.Normalize(member)) is { } memberKey)
                {
                    yield return memberKey;
                }
            }
        }
    }

    private static IEnumerable<string> AnnotatedIn(ISymbol symbol, Compilation compilation)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            var name = Name(attribute);

            if ((RuntimeCalled.Contains(name) || DeclaredUsed.Contains(name)) && SymbolKeys.For(SymbolKeys.Normalize(symbol)) is { } own)
            {
                yield return own;
            }

            if (name == "System.Diagnostics.CodeAnalysis.DynamicDependencyAttribute")
            {
                foreach (var key in DynamicDependencyTargets(attribute, symbol, compilation))
                {
                    yield return key;
                }
            }

            if (name == "System.Runtime.CompilerServices.UnsafeAccessorAttribute" && symbol is IMethodSymbol accessor)
            {
                foreach (var key in UnsafeAccessorTargets(attribute, accessor))
                {
                    yield return key;
                }
            }
        }
    }

    private static string Name(AttributeData attribute) => attribute.AttributeClass?.ToDisplayString() ?? string.Empty;

    /// <summary>
    /// The type a dependency names - by <c>typeof</c>, by metadata name, or the declaring type when
    /// only a member signature is given - with all its members: a signature string is not worth
    /// parsing for what it can only over-root.
    /// </summary>
    private static IEnumerable<string> DynamicDependencyTargets(AttributeData attribute, ISymbol annotated, Compilation compilation)
    {
        var types = new List<ITypeSymbol>();
        foreach (var argument in attribute.ConstructorArguments)
        {
            types.AddRange(TypesIn(argument));
            if (argument.Kind == TypedConstantKind.Primitive && argument.Value is string text && text.Length > 0 &&
                compilation.GetTypeByMetadataName(text) is { } byName)
            {
                types.Add(byName);
            }
        }

        // Only a member signature: it names a member of the annotated one's own type.
        if (types.Count == 0 && annotated.ContainingType is { } own)
        {
            types.Add(own);
        }

        foreach (var type in types)
        {
            if (SymbolKeys.For(SymbolKeys.Normalize(type)) is { } typeKey)
            {
                yield return typeKey;
            }

            foreach (var member in type.GetMembers())
            {
                if (SymbolKeys.For(SymbolKeys.Normalize(member)) is { } key)
                {
                    yield return key;
                }
            }
        }
    }

    /// <summary>
    /// The member an <c>[UnsafeAccessor]</c> extern method reads: on its first parameter's type, or
    /// a type it derives from, under <c>Name</c> or else the extern method's own name. A constructor
    /// accessor names no member, so every constructor of the type is rooted.
    /// </summary>
    private static IEnumerable<string> UnsafeAccessorTargets(AttributeData attribute, IMethodSymbol accessor)
    {
        var kind = attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is int value ? value : -1;
        var target = kind == 0 ? accessor.ReturnType : accessor.Parameters.FirstOrDefault()?.Type;
        var memberName = attribute.NamedArguments.FirstOrDefault(named => named.Key == "Name").Value.Value as string ?? accessor.Name;

        for (var type = target; type is not null; type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                var named = kind == 0
                    ? member is IMethodSymbol { MethodKind: MethodKind.Constructor }
                    : string.Equals(member.Name, memberName, StringComparison.Ordinal);
                if (named && SymbolKeys.For(SymbolKeys.Normalize(member)) is { } key)
                {
                    yield return key;
                }
            }
        }
    }

    /// <summary>
    /// Members, declared on the type or inherited from a base class, that satisfy an interface
    /// declared outside the solution: <c>void IXmlSerializable.WriteXml</c>, or <c>Dispose</c> on a
    /// <c>Base</c> when <c>class Derived : Base, IDisposable</c>.
    /// </summary>
    /// <remarks>
    /// A type that names the interface cannot drop what satisfies it, whoever calls it. For an
    /// interface in the solution the graph's two-way edges already decide. Rooted whether or not the
    /// implementing type is live: a dead type keeps its members out of the findings anyway, and a
    /// dead derived type keeping its base's member out only hides a finding.
    /// </remarks>
    public static IEnumerable<string> ExternalInterfaceImplementations(Compilation compilation, CancellationToken cancellationToken = default)
    {
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            foreach (var contract in type.AllInterfaces)
            {
                if (contract.Locations.Any(location => location.IsInSource))
                {
                    continue;
                }

                foreach (var interfaceMember in contract.GetMembers())
                {
                    var implementation = type.FindImplementationForInterfaceMember(interfaceMember);
                    if (implementation is not null &&
                        implementation.Locations.Any(location => location.IsInSource) &&
                        SymbolKeys.For(SymbolKeys.Normalize(implementation)) is { } key)
                    {
                        yield return key;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Every type and member another assembly can name: public, or protected where a subclass
    /// outside could reach it, in a type that is itself visible all the way out.
    /// </summary>
    /// <remarks>
    /// For a library these are roots, since its callers are not in the solution. For an executable
    /// or a test project the caller decides they are not: nothing references those, and
    /// <c>public</c> there is a habit rather than a contract.
    /// </remarks>
    public static IEnumerable<string> PublicApi(Compilation compilation, CancellationToken cancellationToken = default)
    {
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            if (!IsVisibleOutside(type))
            {
                continue;
            }

            if (SymbolKeys.For(type) is { } typeKey)
            {
                yield return typeKey;
            }

            foreach (var member in type.GetMembers())
            {
                if (member is not INamedTypeSymbol && IsVisibleOutside(member) && SymbolKeys.For(SymbolKeys.Normalize(member)) is { } memberKey)
                {
                    yield return memberKey;
                }
            }
        }
    }

    private static bool IsVisibleOutside(ISymbol symbol)
    {
        for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingSymbol)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<ITypeSymbol> TypesIn(TypedConstant constant) => constant.Kind switch
    {
        TypedConstantKind.Type when constant.Value is ITypeSymbol type => [type],
        TypedConstantKind.Array when !constant.IsNull => constant.Values.SelectMany(TypesIn),
        _ => [],
    };
}
