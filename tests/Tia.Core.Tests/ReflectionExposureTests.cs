using Tia.Core.Model;
using Tia.DeadCode;
using Xunit;

namespace Tia.Core.Tests;

public sealed class ReflectionExposureTests
{
    private const string Library = """
        public abstract class Profile { }
        public static class Mapper { public static void CreateMap<TSource, TDest>() { } public static void Plain(object value) { } }
        """;

    private static (ImpactGraph Graph, IReadOnlyDictionary<string, string> Exposed, ReachabilityResult Result) Analyse(string source)
    {
        var compilation = CompilationHarness.Compile(
            "TestAsm",
            ("/repo/Library.cs", Library),
            ("/repo/Code.cs", source));
        var graph = CompilationHarness.BuildGraph(compilation);
        return (graph, ReflectionExposure.Of(compilation), Reachability.Sweep(graph, Reachability.EntryPoints(graph)));
    }

    private static DeadCodeReport Report(string source)
    {
        var (graph, exposed, result) = Analyse(source);
        return DeadCodeReport.Create("/repo", graph, result, DeadCodeConfig.None, 0, 0, exposed);
    }

    [Fact]
    public void A_member_of_a_type_handed_to_a_generic_method_is_reported_with_low_confidence()
    {
        var report = Report("""
            public static class Program
            {
                public static void Main() => Mapper.CreateMap<Source, int>();
                public sealed class Source { public int GetValue1() => 1; }
            }
            """);

        var finding = Assert.Single(report.Findings, f => f.Symbol.Contains("GetValue1", StringComparison.Ordinal));
        Assert.Equal(Confidence.Low, finding.Confidence);
        Assert.Equal(ReflectionExposure.TypeArgumentReason, finding.Reason);
    }

    [Fact]
    public void A_type_derived_from_a_class_outside_the_solution_is_reported_with_low_confidence()
    {
        var compilation = CompilationHarness.Compile(
            "TestAsm",
            ("/repo/Code.cs", "public static class Program { public static void Main() { } } public sealed class Scanned : System.Exception { }"));

        var exposed = ReflectionExposure.Of(compilation);

        Assert.Contains(ReflectionExposure.ExternalBaseReason, exposed.Values);
    }

    [Fact]
    public void A_member_of_a_type_no_generic_call_or_typeof_names_stays_high_confidence()
    {
        var report = Report("""
            public static class Program
            {
                public static void Main() => Mapper.Plain(new Source());
                public sealed class Source { public int GetValue1() => 1; }
            }
            """);

        var finding = Assert.Single(report.Findings, f => f.Symbol.Contains("GetValue1", StringComparison.Ordinal));
        Assert.Equal(Confidence.High, finding.Confidence);
        Assert.Null(finding.Reason);
    }

    [Fact]
    public void Low_confidence_is_written_to_the_json_report_and_high_confidence_is_not_hidden()
    {
        var report = Report("""
            public static class Program
            {
                public static void Main() => Mapper.CreateMap<Source, int>();
                public sealed class Source { public int GetValue1() => 1; }
                private static void Unused() { }
            }
            """);

        var json = report.ToJson();

        Assert.Contains("\"confidence\": \"Low\"", json, StringComparison.Ordinal);
        Assert.Contains("\"confidence\": \"High\"", json, StringComparison.Ordinal);
    }
}
