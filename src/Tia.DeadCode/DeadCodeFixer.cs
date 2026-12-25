using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Tia.DeadCode;

/// <param name="Files">New text for each file to rewrite, keyed by its path relative to the scanned directory.</param>
/// <param name="Deleted">The findings the rewrite removes.</param>
/// <param name="Skipped">Findings left in place, each with why.</param>
public sealed record FixPlan(
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<Finding> Deleted,
    IReadOnlyList<(Finding Finding, string Reason)> Skipped);

/// <summary>Plans the text edits that delete findings the oracle found safe.</summary>
/// <remarks>
/// Every refusal here leaves a declaration in place, so it can only make the fix smaller, never
/// wrong: a partial type (its parts are in several files), a declarator that shares its
/// declaration with others, a declaration whose surrounding trivia holds a preprocessor directive
/// (removing one half of an <c>#if</c> pair breaks the file), a field or property whose initializer
/// runs code, and a file the edit would leave with a syntax error. What remains is checked once
/// more by a real build in the command.
/// </remarks>
public static class DeadCodeFixer
{
    /// <summary>
    /// The oracle's verdict on every finding <c>fix</c> may delete: all of them with
    /// <paramref name="includeLowConfidence"/>, otherwise the high-confidence ones.
    /// </summary>
    /// <remarks>
    /// A finding left alone is not a companion either. The oracle deletes companions along with a
    /// break, so a dependent that <c>fix</c> will not delete must not be assumed gone: a type is
    /// only safe if what still refers to it stays compilable.
    /// </remarks>
    public static IReadOnlyList<DeletionVerdict> Verdicts(
        string root,
        IReadOnlyList<OracleProject> projects,
        IReadOnlyList<Finding> findings,
        bool includeLowConfidence,
        CancellationToken cancellationToken = default)
    {
        // What <c>fix</c> will refuse is left out before the oracle runs, not after: a method
        // reachable only from a kept field's initializer must be judged with that field still
        // there, or it reads as safe to delete and the build then rejects the whole fix.
        var checkable = (includeLowConfidence
                ? findings
                : findings.Where(finding => finding.Confidence == Confidence.High))
            .Where(finding => Locate(root, projects, finding, cancellationToken) is not { Declaration: { } declaration } || Refusal(declaration) is null)
            .ToList();
        return DeletionOracle.Check(root, projects, checkable, checkable, cancellationToken);
    }

    private static (SyntaxNode? Declaration, SyntaxTree? Tree) Locate(
        string root,
        IReadOnlyList<OracleProject> projects,
        Finding finding,
        CancellationToken cancellationToken)
    {
        foreach (var project in projects)
        {
            var tree = project.Compilation.SyntaxTrees.FirstOrDefault(candidate =>
                string.Equals(Relative(root, candidate.FilePath), finding.File, StringComparison.OrdinalIgnoreCase));
            if (tree is not null && DeletionOracle.Declaration(tree, finding, cancellationToken) is { } found)
            {
                return (found, tree);
            }
        }

        return (null, null);
    }

    public static FixPlan Plan(string root, IReadOnlyList<OracleProject> projects, IReadOnlyList<Finding> findings, CancellationToken cancellationToken = default)
    {
        var skipped = new List<(Finding, string)>();
        var deleted = new List<Finding>();
        var edits = new Dictionary<string, (SourceText Text, List<(TextSpan Span, Finding Finding)> Spans)>(StringComparer.OrdinalIgnoreCase);

        foreach (var finding in findings)
        {
            if (edits.TryGetValue(finding.File, out var seen) && seen.Spans.Any(entry => entry.Finding == finding))
            {
                continue;
            }

            var (declaration, tree) = Locate(root, projects, finding, cancellationToken);
            if (declaration is null || tree is null)
            {
                skipped.Add((finding, "its declaration was not found in the source"));
                continue;
            }

            if (Refusal(declaration) is { } reason)
            {
                skipped.Add((finding, reason));
                continue;
            }

            var target = declaration is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: { } field } } ? field : declaration;
            if (!edits.TryGetValue(finding.File, out var entry))
            {
                entry = (tree.GetText(cancellationToken), []);
                edits[finding.File] = entry;
            }

            entry.Spans.Add((target.FullSpan, finding));
        }

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (file, (text, spans)) in edits)
        {
            // A declaration inside another one that is going anyway is covered by the outer one.
            var outer = spans.Where(span => !spans.Any(other => other.Span != span.Span && other.Span.Contains(span.Span))).DistinctBy(span => span.Span).ToList();
            var edited = text.WithChanges(outer.Select(span => new TextChange(span.Span, string.Empty)));
            if (CSharpSyntaxTree.ParseText(edited.ToString(), cancellationToken: cancellationToken).GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                skipped.AddRange(spans.Select(span => (span.Finding, "deleting it would leave the file with a syntax error")));
                continue;
            }

            files[file] = edited.ToString();
            deleted.AddRange(spans.Select(span => span.Finding));
        }

        return new FixPlan(files, deleted, skipped);
    }

    private static string? Refusal(SyntaxNode declaration)
    {
        if (declaration is TypeDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return "it is a partial type, whose parts are not all in one place";
        }

        if (declaration is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: > 1 } })
        {
            return "its declaration declares several fields";
        }

        if (declaration is EnumMemberDeclarationSyntax)
        {
            return "it is an enum member, whose value others may depend on";
        }

        // Deleting the declaration deletes whatever its initializer does, and that is behaviour: a
        // never-read `static readonly IDisposable _registration = Register();` registers something.
        // The build passes and the program's output changes, which is the worst thing this command
        // can do. Only an initializer made of values is taken out.
        if (InitializerOf(declaration) is { } initializer && !IsPlainValue(initializer))
        {
            return "its initializer runs code, which deleting it would stop";
        }

        var target = declaration is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: { } field } } ? field : declaration;
        return target.GetLeadingTrivia().Concat(target.GetTrailingTrivia()).Any(trivia => trivia.IsDirective)
            ? "a preprocessor directive sits next to it"
            : null;
    }

    private static ExpressionSyntax? InitializerOf(SyntaxNode declaration) => declaration switch
    {
        VariableDeclaratorSyntax { Initializer: { } initializer } => initializer.Value,
        PropertyDeclarationSyntax { Initializer: { } initializer } => initializer.Value,
        _ => null,
    };

    /// <summary>
    /// An expression that only produces a value: literals, <c>default</c>, <c>typeof</c>,
    /// <c>nameof</c>, names and their members, operators over those, conditionals, casts, tuples,
    /// array and collection creation over those, and lambdas (creating one runs nothing).
    /// </summary>
    /// <remarks>
    /// Anything else - a call, a constructor, an assignment or subscription, an await, an indexer - may
    /// run code whose effect the program relies on, so it is not plain. A refusal only leaves a
    /// declaration in place, so an expression wrongly called not-plain costs a missed cleanup, never
    /// a changed program.
    /// </remarks>
    private static bool IsPlainValue(SyntaxNode node) => node switch
    {
        LiteralExpressionSyntax or DefaultExpressionSyntax or TypeOfExpressionSyntax or SizeOfExpressionSyntax or SimpleNameSyntax => true,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } => true,
        ParenthesizedLambdaExpressionSyntax or SimpleLambdaExpressionSyntax or AnonymousMethodExpressionSyntax => true,
        MemberAccessExpressionSyntax access => IsPlainValue(access.Expression),
        ParenthesizedExpressionSyntax parenthesized => IsPlainValue(parenthesized.Expression),
        CastExpressionSyntax cast => IsPlainValue(cast.Expression),
        PrefixUnaryExpressionSyntax prefix => !prefix.IsKind(SyntaxKind.PreIncrementExpression) && !prefix.IsKind(SyntaxKind.PreDecrementExpression) && IsPlainValue(prefix.Operand),
        BinaryExpressionSyntax binary => IsPlainValue(binary.Left) && IsPlainValue(binary.Right),
        ConditionalExpressionSyntax conditional => IsPlainValue(conditional.Condition) && IsPlainValue(conditional.WhenTrue) && IsPlainValue(conditional.WhenFalse),
        TupleExpressionSyntax tuple => tuple.Arguments.All(argument => IsPlainValue(argument.Expression)),
        InterpolatedStringExpressionSyntax interpolated => interpolated.Contents.OfType<InterpolationSyntax>().All(part => IsPlainValue(part.Expression)),
        ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.All(IsPlainValue),
        ImplicitArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.All(IsPlainValue),
        CollectionExpressionSyntax collection => collection.Elements.All(element => element is ExpressionElementSyntax value && IsPlainValue(value.Expression)),
        _ => false,
    };

    private static string Relative(string root, string path) =>
        path.Length == 0 ? path : Path.GetRelativePath(root, path).Replace('\\', '/');
}
