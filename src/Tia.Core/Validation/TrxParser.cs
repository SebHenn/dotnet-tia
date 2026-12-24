using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Tia.Core.Validation;

/// <param name="Seconds">What the result took, from its <c>duration</c>, when the runner wrote one (#91).</param>
public sealed record TestOutcome(string Name, string Result, double? Seconds = null);

/// <summary>
/// Reads TRX result files. Both runners can emit them - VSTest with
/// <c>--logger trx</c>, Microsoft.Testing.Platform with <c>--report-trx</c> - which makes TRX the
/// one result format the harness can rely on across all four frameworks.
/// </summary>
/// <remarks>
/// <para>
/// The name a result carries is not the same across frameworks, and the difference is not
/// cosmetic. xUnit writes <c>testName="Ns.Cls.Method"</c>; NUnit writes <c>testName="Method"</c>
/// and puts the class in the test *definition* instead. The harness compares these against the
/// fully qualified names the selection produces, so reading <c>testName</c> alone meant that on
/// any NUnit repository every failing test looked unselected.
/// </para>
/// <para>
/// That is not a cosmetic bug either: it made the correctness gate report catastrophic misses that
/// were entirely its own. On NodaTime it claimed 362 of them. A gate that cries wolf is as useless
/// as one that stays silent, and rather more expensive - the first instinct on seeing that number
/// is to start weakening the engine to satisfy it.
/// </para>
/// </remarks>
public static class TrxParser
{
    public static IReadOnlyList<TestOutcome> Parse(string trxPath)
    {
        var document = XDocument.Load(trxPath);

        // The definition is the only place the class is recorded by every runner.
        var qualified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var unitTest in document.Descendants().Where(e => e.Name.LocalName == "UnitTest"))
        {
            var id = unitTest.Attribute("id")?.Value;
            var method = unitTest.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod");
            var name = method?.Attribute("name")?.Value;

            if (id is not null && name is not null)
            {
                qualified[id] = Qualify(method!.Attribute("className")?.Value, name);
            }
        }

        var results = new List<TestOutcome>();

        foreach (var element in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            var outcome = element.Attribute("outcome")?.Value;
            if (outcome is null)
            {
                continue;
            }

            var testId = element.Attribute("testId")?.Value;
            var name = testId is not null && qualified.TryGetValue(testId, out var fromDefinition)
                ? fromDefinition
                : element.Attribute("testName")?.Value;

            if (name is not null)
            {
                var duration = element.Attribute("duration")?.Value;
                double? seconds = duration is not null && TimeSpan.TryParse(duration, CultureInfo.InvariantCulture, out var span)
                    ? span.TotalSeconds
                    : null;
                results.Add(new TestOutcome(name, outcome, seconds));
            }
        }

        return results;
    }

    public static IReadOnlyList<string> FailedTests(string trxPath) =>
    [
        .. Parse(trxPath)
            .Where(r => r.Result.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Name),
    ];

    /// <summary>
    /// What went wrong in a run, as text: the message and stack trace of every failed result, and
    /// every run-level error - which is where a runner records a test host that crashed.
    /// </summary>
    /// <remarks>
    /// Never the names. A test called <c>Reports_an_OutOfMemoryException</c>, or a data case whose
    /// argument mentions one, is in the file whether it passed or not, and a search over the whole
    /// file found it in every run. Gating tia on itself did exactly that, once its own suite had
    /// such a test: all fifteen samples read as out of memory.
    /// </remarks>
    public static string FailureText(string trxPath)
    {
        var document = XDocument.Load(trxPath);
        var text = new StringBuilder();

        foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            if (!string.Equals(result.Attribute("outcome")?.Value, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var detail in result.Descendants().Where(e => e.Name.LocalName is "Message" or "StackTrace"))
            {
                text.AppendLine(detail.Value);
            }
        }

        foreach (var runInfo in document.Descendants().Where(e => e.Name.LocalName == "RunInfo"))
        {
            foreach (var detail in runInfo.Descendants().Where(e => e.Name.LocalName == "Text"))
            {
                text.AppendLine(detail.Value);
            }
        }

        return text.ToString();
    }

    private static string Qualify(string? className, string name) =>
        string.IsNullOrEmpty(className) || name.StartsWith(className + ".", StringComparison.Ordinal)
            ? name
            : className + "." + name;

    /// <summary>
    /// Strips what a runner adds to a test's name and the selection does not carry, so
    /// <c>Ns.Cls.Method(value: 3)</c> compares equal to the method the selection names, and so does
    /// <c>Ns.Gen&lt;Int32&gt;.Method</c> to <c>Ns.Gen`1.Method</c>.
    /// </summary>
    /// <remarks>
    /// Every parenthesised group, not just a trailing one: NUnit puts the arguments of a
    /// parameterised *fixture* in the class name, so the qualified name can read
    /// <c>Ns.Cls(3).Method(4)</c> and cutting at the first bracket would throw the method away.
    /// A generic fixture is reported with its type arguments in angle brackets and declared with an
    /// arity (<c>Ns.Gen&lt;Int32&gt;</c> against <c>Ns.Gen`1</c>), so the type arguments are folded
    /// to the arity they imply and both spell <c>Ns.Gen`1</c>. The arity stays: <c>Ns.Gen</c> and
    /// <c>Ns.Gen&lt;Int32&gt;</c> are different classes, and a test of one must not read as a test of
    /// the other. Applied to the selection's own names as well, so the two sides still agree.
    /// </remarks>
    public static string NormalizeTestName(string reportedName)
    {
        if (reportedName.AsSpan().IndexOfAny('(', '<') < 0)
        {
            return reportedName.Trim();
        }

        var builder = new StringBuilder(reportedName.Length);
        var parentheses = 0;
        var angles = 0;
        var arguments = 1;

        foreach (var character in reportedName)
        {
            // Angle brackets only count outside parentheses: a data-case argument such as "a -> b"
            // is text, not a type argument list.
            if (character == '(')
            {
                parentheses++;
            }
            else if (character == ')')
            {
                parentheses = Math.Max(0, parentheses - 1);
            }
            else if (parentheses > 0)
            {
                continue;
            }
            else if (character == '<')
            {
                angles++;
                arguments = angles == 1 ? 1 : arguments;
            }
            else if (character == '>' && angles > 0)
            {
                angles--;
                if (angles == 0)
                {
                    builder.Append('`').Append(arguments);
                }
            }
            else if (angles > 0)
            {
                // Top-level commas only: Dict<String, List<A, B>> has two arguments, not three.
                if (character == ',' && angles == 1)
                {
                    arguments++;
                }
            }
            else
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Trim();
    }
}
