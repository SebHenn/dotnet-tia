using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tia.Core.Model;

namespace Tia.Core.Analysis;

// Calls the source never names: Dispose from a using, ToString from formatting and concatenation.
public sealed partial class ReferenceGraphBuilder
{
    /// <summary>
    /// The <c>Dispose</c> a <c>using</c> will call. Nothing in <c>using var x = new Foo();</c>
    /// names it, and a broken <c>Dispose</c> is exactly the kind of thing a test notices.
    /// </summary>
    private void AddDisposalReference(
        ImpactGraph graph,
        SemanticModel model,
        ExpressionSyntax? typeOrExpression,
        string source,
        CancellationToken cancellationToken)
    {
        if (typeOrExpression is null || model.GetTypeInfo(typeOrExpression, cancellationToken).Type is not { } type)
        {
            return;
        }

        foreach (var member in type.GetMembers())
        {
            if (member is IMethodSymbol { Parameters.Length: 0, Name: "Dispose" or "DisposeAsync" })
            {
                AddReference(graph, member, source, EdgeKind.Reference);
            }
        }
    }

    /// <summary>
    /// The members the compiler calls for an index or range, a <c>fixed</c> pin, a condition on a
    /// user type and a tuple comparison, none of which a source line names (TR3).
    /// </summary>
    /// <remarks>
    /// <c>ring[^1]</c> reads the type's <c>Length</c> or <c>Count</c>, <c>ring[1..3]</c> calls its
    /// <c>Slice</c>, <c>fixed (T* p = ring)</c> calls <c>GetPinnableReference</c>, <c>a &amp;&amp; b</c>
    /// and <c>if (a)</c> call the <c>operator true</c> and <c>operator false</c> of a type that has
    /// them, and <c>(a, b) == (c, d)</c> compares each pair with the element type's <c>==</c>.
    /// GetSymbolInfo returns the indexer, the operator or nothing, not these, so a test that
    /// reached the change only this way was left out. Each is taken by name from the type and the
    /// types it inherits from or constrains, over every overload and including both of
    /// true/false when only one runs. That is a superset of what the compiler binds to, so it can
    /// only over-select; a name the type does not declare adds nothing.
    /// </remarks>
    private void AddImplicitMemberReads(
        ImpactGraph graph,
        SemanticModel model,
        SyntaxNode node,
        string source,
        CancellationToken cancellationToken)
    {
        switch (node)
        {
            case ElementAccessExpressionSyntax access when access.ArgumentList.Arguments.Any(a => IsIndexOrRange(model, a.Expression, cancellationToken)):
                AddIndexSupport(graph, model.GetTypeInfo(access.Expression, cancellationToken).Type, source);
                break;

            // `r?[^1]`: the receiver is the expression the `?` follows.
            case ElementBindingExpressionSyntax binding when binding.ArgumentList.Arguments.Any(a => IsIndexOrRange(model, a.Expression, cancellationToken)):
                AddIndexSupport(graph, model.GetTypeInfo(ConditionalReceiverOf(binding)?.Expression ?? binding, cancellationToken).Type, source);
                break;

            // `new Ring { [^1] = 1 }` and `R = { [^1] = 1 }`: the receiver is what is being initialised.
            case ImplicitElementAccessSyntax implicitAccess when implicitAccess.ArgumentList.Arguments.Any(a => IsIndexOrRange(model, a.Expression, cancellationToken)):
                if (implicitAccess.Parent?.Parent is InitializerExpressionSyntax { Parent: { } initialised })
                {
                    var receiver = initialised is AssignmentExpressionSyntax assignment ? assignment.Left : initialised;
                    AddIndexSupport(graph, model.GetTypeInfo(receiver, cancellationToken).Type, source);
                }

                break;

            // `r is [.., 0]`, `r is [_, .. var rest]`: the pattern reads Length or Count, the
            // indexer and Slice of the matched type.
            case ListPatternSyntax or SlicePatternSyntax:
                AddIndexSupport(graph, FirstListPatternInput(model, node, cancellationToken), source);
                break;

            case FixedStatementSyntax fixedStatement:
                foreach (var variable in fixedStatement.Declaration.Variables)
                {
                    if (variable.Initializer is { } initializer)
                    {
                        var pinned = model.GetTypeInfo(initializer.Value, cancellationToken).Type;
                        AddNamedMembers(graph, pinned, source, "GetPinnableReference");

                        // An extension GetPinnableReference is not a member of the type.
                        foreach (var symbol in model.LookupSymbols(initializer.SpanStart, pinned, "GetPinnableReference", includeReducedExtensionMethods: true))
                        {
                            AddReference(graph, symbol is IMethodSymbol { ReducedFrom: { } reducedFrom } ? reducedFrom : symbol, source, EdgeKind.Reference);
                        }
                    }
                }

                break;

            // `a && b` runs operator false on `a` and then `operator &` on both; when only `b` is
            // of the user type, `a` is converted to it first, so either operand's type, and the
            // type of the whole expression, can carry the true/false that runs.
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression or (int)SyntaxKind.LogicalOrExpression } logical:
                AddTruthOperators(graph, model.GetTypeInfo(logical.Left, cancellationToken).Type, source);
                AddTruthOperators(graph, model.GetTypeInfo(logical.Right, cancellationToken).Type, source);
                AddTruthOperators(graph, model.GetTypeInfo(logical, cancellationToken).Type, source);
                break;

            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } comparison:
                AddTupleOperand(graph, model, comparison.Left, source, cancellationToken);
                AddTupleOperand(graph, model, comparison.Right, source, cancellationToken);
                break;

            case IfStatementSyntax conditional:
                AddConditionOperators(graph, model, conditional.Condition, source, cancellationToken);
                break;
            case WhileStatementSyntax loop:
                AddConditionOperators(graph, model, loop.Condition, source, cancellationToken);
                break;
            case DoStatementSyntax doLoop:
                AddConditionOperators(graph, model, doLoop.Condition, source, cancellationToken);
                break;
            case ForStatementSyntax forLoop when forLoop.Condition is not null:
                AddConditionOperators(graph, model, forLoop.Condition, source, cancellationToken);
                break;
            case ConditionalExpressionSyntax ternary:
                AddConditionOperators(graph, model, ternary.Condition, source, cancellationToken);
                break;
            case WhenClauseSyntax whenClause:
                AddConditionOperators(graph, model, whenClause.Condition, source, cancellationToken);
                break;
            case CatchFilterClauseSyntax filter:
                AddConditionOperators(graph, model, filter.FilterExpression, source, cancellationToken);
                break;
        }
    }

    private static ConditionalAccessExpressionSyntax? ConditionalReceiverOf(SyntaxNode binding) =>
        binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(c => c.WhenNotNull.Span.Contains(binding.Span));

    private static ITypeSymbol? FirstListPatternInput(SemanticModel model, SyntaxNode pattern, CancellationToken cancellationToken) =>
        (model.GetOperation(pattern, cancellationToken) as Microsoft.CodeAnalysis.Operations.IPatternOperation)?.InputType;

    private static bool IsIndexOrRange(SemanticModel model, ExpressionSyntax expression, CancellationToken cancellationToken) =>
        expression is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.IndexExpression } or RangeExpressionSyntax ||
        model.GetTypeInfo(expression, cancellationToken).Type is { Name: "Index" or "Range", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

    /// <summary>What an implicit index, a range or a list pattern calls: Length or Count, the indexer and Slice.</summary>
    private void AddIndexSupport(ImpactGraph graph, ITypeSymbol? type, string source)
    {
        AddNamedMembers(graph, type, source, "Length", "Count", "Slice");
        foreach (var candidate in TypesWithMembers(type))
        {
            foreach (var member in candidate.GetMembers())
            {
                if (member is IPropertySymbol { IsIndexer: true })
                {
                    AddReference(graph, member, source, EdgeKind.Reference);
                }
            }
        }
    }

    private void AddTruthOperators(ImpactGraph graph, ITypeSymbol? type, string source) =>
        AddNamedMembers(graph, type, source, "op_True", "op_False");

    private void AddConditionOperators(ImpactGraph graph, SemanticModel model, ExpressionSyntax condition, string source, CancellationToken cancellationToken) =>
        AddTruthOperators(graph, model.GetTypeInfo(condition, cancellationToken).Type, source);

    /// <summary>
    /// A comparison operand that is a tuple, by its type or - when it has none, as in
    /// <c>(a, null)</c> - by the elements it is written from.
    /// </summary>
    private void AddTupleOperand(ImpactGraph graph, SemanticModel model, ExpressionSyntax operand, string source, CancellationToken cancellationToken)
    {
        while (operand is ParenthesizedExpressionSyntax parenthesized)
        {
            operand = parenthesized.Expression;
        }

        if (operand is TupleExpressionSyntax literal)
        {
            foreach (var argument in literal.Arguments)
            {
                AddTupleOperand(graph, model, argument.Expression, source, cancellationToken);
                AddElementComparison(graph, model.GetTypeInfo(argument.Expression, cancellationToken).Type, source);
            }

            return;
        }

        if (UnwrapNullable(model.GetTypeInfo(operand, cancellationToken).Type) is { IsTupleType: true } tuple)
        {
            AddTupleComparisons(graph, tuple, source);
        }
    }

    private void AddTupleComparisons(ImpactGraph graph, ITypeSymbol tuple, string source)
    {
        if (tuple is not INamedTypeSymbol { IsTupleType: true } named)
        {
            return;
        }

        foreach (var element in named.TupleElements)
        {
            var elementType = UnwrapNullable(element.Type);
            if (elementType is { IsTupleType: true })
            {
                AddTupleComparisons(graph, elementType, source);
            }

            AddElementComparison(graph, element.Type, source);
        }
    }

    /// <summary>
    /// One element pair of a tuple comparison: the element type's <c>==</c> and <c>!=</c>, what
    /// the compiler then does with their result - <c>operator true</c> and <c>false</c> or a
    /// conversion to bool, taken on the operators' return types - and the element's own
    /// conversions, which apply when the two tuples' element types differ.
    /// </summary>
    private void AddElementComparison(ImpactGraph graph, ITypeSymbol? element, string source)
    {
        AddNamedMembers(graph, element, source, "op_Equality", "op_Inequality", "op_True", "op_False", "op_Implicit");
        foreach (var candidate in TypesWithMembers(element))
        {
            foreach (var name in new[] { "op_Equality", "op_Inequality" })
            {
                foreach (var member in candidate.GetMembers(name))
                {
                    if (member is IMethodSymbol { ReturnType: { } result })
                    {
                        AddNamedMembers(graph, result, source, "op_True", "op_False", "op_Implicit");
                    }
                }
            }
        }
    }

    private static ITypeSymbol? UnwrapNullable(ITypeSymbol? type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type;

    private void AddNamedMembers(ImpactGraph graph, ITypeSymbol? type, string source, params string[] names)
    {
        foreach (var candidate in TypesWithMembers(type))
        {
            foreach (var name in names)
            {
                foreach (var member in candidate.GetMembers(name))
                {
                    AddReference(graph, member, source, EdgeKind.Reference);
                }
            }
        }
    }

    /// <summary>The type, what it inherits from and implements, and what a type parameter is constrained to.</summary>
    private static IEnumerable<ITypeSymbol> TypesWithMembers(ITypeSymbol? type)
    {
        type = UnwrapNullable(type);

        // bool declares none of what is looked up, and every condition in a program asks.
        if (type is null or { SpecialType: SpecialType.System_Boolean })
        {
            yield break;
        }

        if (type is ITypeParameterSymbol parameter)
        {
            foreach (var constraint in parameter.ConstraintTypes)
            {
                foreach (var inner in TypesWithMembers(constraint))
                {
                    yield return inner;
                }
            }

            yield break;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }

        foreach (var implemented in type.AllInterfaces)
        {
            yield return implemented;
        }
    }

    /// <summary>
    /// Connects a formatted value to the <c>ToString</c> it will actually call.
    /// </summary>
    /// <remarks>
    /// Nothing in <c>$"{instant}"</c> names <c>Instant.ToString</c>: the interpolation binds to the
    /// handler's <c>AppendFormatted</c>, and the call to the value's own formatting happens inside
    /// it. So a method whose entire body is an interpolated string had no edge to the types it
    /// formats. The NodaTime gate found it - <c>ZoneInterval.ToString</c> formats an
    /// <c>Instant</c>, breaking the Instant pattern parser broke it, and nothing connected the two.
    /// The type is known statically here even though the call is not, which is what makes this
    /// exact rather than a widening.
    /// </remarks>
    private void AddFormattingReference(
        ImpactGraph graph,
        SemanticModel model,
        ExpressionSyntax expression,
        string source,
        CancellationToken cancellationToken)
    {
        if (model.GetTypeInfo(expression, cancellationToken).Type is not { } type)
        {
            return;
        }

        foreach (var member in type.GetMembers("ToString"))
        {
            if (member is IMethodSymbol { Parameters.Length: 0 } or IMethodSymbol { Parameters.Length: 2 })
            {
                AddReference(graph, member, source, EdgeKind.Reference);
            }
        }
    }

    /// <summary>
    /// Records a formatted value as handed to code outside the solution, which is what formatting
    /// is: the interpolation handler or <c>string.Concat</c> calls the value's <c>ToString</c>, or
    /// <c>TryFormat</c> in preference to it (#120).
    /// </summary>
    /// <remarks>
    /// The edge in <see cref="AddFormattingReference"/> reaches a <c>ToString</c> declared on the
    /// static type, and nothing else: not one it inherits from a base class, not an override in the
    /// class behind an interface-typed value, not <c>TryFormat</c>. The type's dispatch hub already
    /// holds all of those and is linked along the hierarchy, so a site of it reaches them. A string
    /// operand is not formatted and adds nothing.
    /// </remarks>
    private void AddFormattedValueSite(
        ImpactGraph graph,
        SemanticModel model,
        ExpressionSyntax expression,
        string memberKey,
        CancellationToken cancellationToken)
    {
        if (model.GetTypeInfo(expression, cancellationToken).Type is { SpecialType: not SpecialType.System_String } type)
        {
            AddDispatchSite(graph, type, memberKey);
        }
    }
}
