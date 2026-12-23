using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tia.Core.Analysis;
using Tia.Core.Model;

namespace Tia.DeadCode;

/// <summary>
/// Fields of a test class that the test graph keeps alive and nothing else uses.
/// </summary>
/// <remarks>
/// <para>
/// The impact graph makes every field and property of a test class a dependency of every test in
/// it, because a changed initialiser has to rerun the class. That is right for choosing tests and
/// wrong for finding dead code: a field nothing reads is then "used" by the tests, so it is never
/// reported. On NodaTime three fields maintainers deleted as unreferenced were missed this way.
/// </para>
/// <para>
/// A field is released from that rule only when nothing could still reach it by name. A test
/// framework reads a data source by the string an attribute carries, <c>[TestCaseSource("Name")]</c>,
/// <c>[MemberData("Name")]</c>, <c>[DynamicData("Name")]</c>, so any field named by a string
/// constant in any attribute stays, whichever attribute and whichever class it is on. A field with
/// an attribute of its own stays, and so does a constant, which the compiler folds into its users.
/// Properties are never released: a framework sets them by name (MSTest's <c>TestContext</c>) or
/// through an attribute-driven injection.
/// </para>
/// <para>
/// Releasing a field cannot hide a finding and cannot create a wrong one beyond what an unused
/// field in any other class already risks. The edge is only skipped when it is the sole edge
/// between the field and the test, so a test that reads the field keeps it. What is left to a wrong
/// finding is a field read some way the compilation cannot see (reflection by a name built at run
/// time), which the finder reports for every class.
/// </para>
/// </remarks>
public static class TestClassFields
{
    /// <summary>Every string constant handed to any attribute in these compilations.</summary>
    public static HashSet<string> NamesGivenToAttributes(IEnumerable<Compilation> compilations, CancellationToken cancellationToken = default)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var compilation in compilations)
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                SemanticModel? model = null;
                foreach (var argument in tree.GetRoot(cancellationToken).DescendantNodes().OfType<AttributeArgumentSyntax>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    model ??= compilation.GetSemanticModel(tree);

                    // The compiler's folded value, so `"A" + "B"`, a const and `nameof(X)` all arrive
                    // as the string a framework will look for.
                    if (model.GetConstantValue(argument.Expression, cancellationToken) is { HasValue: true, Value: string text })
                    {
                        names.Add(text);
                    }
                }
            }
        }

        return names;
    }

    /// <summary>
    /// Keys of the fields in <paramref name="compilation"/> that no attribute names, that carry no
    /// attribute themselves and are not constants.
    /// </summary>
    public static IEnumerable<string> Unnamed(Compilation compilation, IReadOnlySet<string> named, CancellationToken cancellationToken = default)
    {
        foreach (var type in ReferenceGraphBuilder.EnumerateSourceTypes(compilation, cancellationToken))
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol { IsImplicitlyDeclared: false, IsConst: false, AssociatedSymbol: null } field &&
                    field.GetAttributes().IsEmpty &&
                    !named.Contains(field.Name) &&
                    SymbolKeys.For(field) is { } key)
                {
                    yield return key;
                }
            }
        }
    }
}
