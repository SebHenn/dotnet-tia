using System.Text;
using Tia.Core.Model;

namespace Tia.Frameworks.Dialects;

/// <summary>
/// The VSTest expression dialect: <c>--filter "FullyQualifiedName~A|FullyQualifiedName~B"</c>.
/// Used by xUnit v2, by xUnit v3 over the VSTest bridge, and by NUnit and MSTest under either
/// runner - three of the four supported frameworks share it.
/// </summary>
public sealed class VsTestFilterDialect : IFilterDialect
{
    public string Name => "vstest";

    public IReadOnlyList<string> BuildArguments(IReadOnlyList<TestMethod> selected, IReadOnlyList<TestMethod> allInProject)
    {
        if (selected.Count == 0)
        {
            return [];
        }

        var builder = new StringBuilder();

        foreach (var term in Terms(selected, allInProject))
        {
            if (builder.Length > 0)
            {
                builder.Append('|');
            }

            // `~` (contains) rather than `=` (equals): a data-driven test's reported name carries
            // its arguments - `Ns.Cls.Method(x: 1)` - which an equality filter would never match.
            // It is also what lets a class name stand for every test inside it.
            if (term.AndContains is null)
            {
                builder.Append("FullyQualifiedName~").Append(Escape(term.Contains));
            }
            else
            {
                builder.Append("(FullyQualifiedName~").Append(Escape(term.Contains))
                    .Append("&FullyQualifiedName~").Append(Escape(term.AndContains)).Append(')');
            }
        }

        return ["--filter", builder.ToString()];
    }

    /// <summary>
    /// The substrings the emitted filter matches on: one per collapsed class, one per remaining
    /// test.
    /// </summary>
    /// <remarks>
    /// Shared with <see cref="ExtraMatches"/> rather than reproduced there. It used to be
    /// reproduced, and the two drifted in the one case where they differ: a collapsed class emits
    /// <c>Ns.Cls.</c> while the residue was computed from the selected method names, so a nested
    /// class - whose reported name has its outer class's as a prefix - was matched by the filter
    /// and reported by nobody. Over-selection this tool cannot see is over-selection it cannot
    /// warn about.
    /// </remarks>
    private static List<Term> Terms(IReadOnlyList<TestMethod> selected, IReadOnlyList<TestMethod> allInProject)
    {
        var collapsed = ClassCollapser.Collapse(selected, allInProject);
        var terms = new List<Term>();
        var seen = new HashSet<(string, string?)>();

        foreach (var test in collapsed.WholeClasses)
        {
            Add(new Term(ClassCollapser.FullClassName(test) + ".", null, Loose: false));

            if (test.IsParameterizedFixture)
            {
                Add(new Term(FixtureClassPrefix(test), null, Loose: true));
            }
        }

        foreach (var test in collapsed.IndividualTests)
        {
            Add(new Term(test.FullyQualifiedName, null, Loose: false));

            if (test.IsParameterizedFixture)
            {
                Add(new Term(FixtureClassPrefix(test), "." + test.MethodName, Loose: true));
            }
        }

        return terms;

        void Add(Term term)
        {
            if (seen.Add((term.Contains, term.AndContains)))
            {
                terms.Add(term);
            }
        }
    }

    /// <summary>
    /// The part of a parameterised or generic fixture's name that survives however the runner
    /// decorates it: <c>Ns.Cls</c> for <c>Ns.Cls(1).Method</c>, <c>Ns.Gen</c> for
    /// <c>Ns.Gen&lt;Int32&gt;.Method</c>, where the declared name is <c>Ns.Gen`1</c>.
    /// </summary>
    /// <remarks>
    /// Sent next to the plain name, not instead of it, so a class that is flagged but reported
    /// without arguments is still found. No bracket goes into the term: the NUnit adapter fails
    /// outright ("Insufficient memory to continue") on an escaped <c>\(</c> in a filter value.
    /// The price is that the term also matches any class whose name starts the same, which
    /// <see cref="ExtraMatches"/> reports.
    /// </remarks>
    private static string FixtureClassPrefix(TestMethod test)
    {
        var name = ClassCollapser.FullClassName(test);
        var arity = name.IndexOf('`', StringComparison.Ordinal);
        return arity >= 0 ? name[..arity] : name;
    }

    /// <summary>
    /// A substring the filter matches on, optionally together with a second one that must also be
    /// present - the class prefix of a fixture and then the method, for a name whose middle the
    /// analysis cannot know.
    /// </summary>
    private sealed record Term(string Contains, string? AndContains, bool Loose);

    /// <summary>Whether the emitted <paramref name="term"/> matches <paramref name="candidate"/>.</summary>
    private static bool Matches(Term term, TestMethod candidate)
    {
        // The runner's name for the candidate is not known here, so its declared name stands in
        // for it: a loose term matches what the declared name contains, which is at least
        // everything that starts the same way. Reporting that is the safe direction.
        var name = candidate.FullyQualifiedName;
        return name.Contains(term.Contains, StringComparison.Ordinal) &&
               (term.AndContains is null || name.Contains(term.AndContains, StringComparison.Ordinal));
    }

    /// <summary>
    /// A contains-match also matches any test whose reported name has an emitted term as a
    /// substring - <c>Add</c> and <c>AddRange</c>, for instance, or every test of
    /// <c>Ns.Cls.Nested</c> when <c>Ns.Cls.</c> was collapsed. That is safe, but it is
    /// over-selection and gets reported.
    /// </summary>
    public IReadOnlyList<TestMethod> ExtraMatches(IReadOnlyList<TestMethod> selected, IReadOnlyList<TestMethod> allInProject)
    {
        if (selected.Count == 0)
        {
            return [];
        }

        var selectedNames = new HashSet<string>(selected.Select(t => t.FullyQualifiedName), StringComparer.Ordinal);
        var terms = Terms(selected, allInProject);

        return [.. allInProject.Where(candidate =>
            !selectedNames.Contains(candidate.FullyQualifiedName) &&
            terms.Any(term => Matches(term, candidate)))];
    }

    internal static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}
