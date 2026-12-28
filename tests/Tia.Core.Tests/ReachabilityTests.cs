using Tia.DeadCode;

namespace Tia.Core.Tests;

public sealed class ReachabilityTests
{
    private static IReadOnlyList<string> Unreached(string source, bool library = false)
    {
        var compilation = CompilationHarness.CompileValid(source);
        var graph = CompilationHarness.BuildGraph(compilation);
        var roots = Reachability.EntryPoints(graph)
            .Concat(CompilationRoots.AssemblyAttributes(compilation))
            .Concat(CompilationRoots.AnnotatedRoots(compilation));
        if (library)
        {
            roots = roots.Concat(CompilationRoots.PublicApi(compilation));
        }

        return [.. Reachability.Sweep(graph, roots).Unreached.Select(node => node.DisplayName)];
    }

    /// <summary>
    /// An annotation that says something outside the source uses a member keeps it. Without them a
    /// <c>[ModuleInitializer]</c> in an application is reported, and <c>fix</c> deletes it: the build
    /// passes and the start-up code is gone. The same source without the annotation is reported, so
    /// it is the annotation that keeps it.
    /// </summary>
    [Theory]
    [InlineData("[System.Runtime.CompilerServices.ModuleInitializer]", "internal static void Start() { }", "Holder.Start()")]
    [InlineData("[JetBrains.Annotations.UsedImplicitly]", "internal static void Reflected() { }", "Holder.Reflected()")]
    [InlineData("[System.Diagnostics.CodeAnalysis.DynamicDependency(\"Hidden\", typeof(Target))]", "internal static void Entry() { }", "Target.Hidden()")]
    [InlineData("[System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"Hidden\")]", "internal static extern void Reach(Target target);", "Target.Hidden()")]
    public void A_member_an_annotation_says_something_outside_uses_is_not_reported(string annotation, string member, string kept)
    {
        string Source(string line) => $$"""
            namespace JetBrains.Annotations { public sealed class UsedImplicitlyAttribute : System.Attribute { } }
            public sealed class Target
            {
                private void Hidden() { }
                public static void Make() { }
            }
            public static class Holder
            {
                {{line}}
                {{member}}
                public static void Used() { }
            }
            public static class Program { public static void Main() { Target.Make(); Holder.Used(); } }
            """;

        Assert.DoesNotContain(kept, Unreached(Source(annotation)));
        Assert.Contains(kept, Unreached(Source(string.Empty)));
    }

    /// <summary>
    /// A constructor runs a field's initializer, which the impact graph records as an edge from the
    /// field to the constructor. The finder must not read that as the constructor using the field:
    /// a field nothing reads is still reported when the type is constructed.
    /// </summary>
    [Fact]
    public void A_field_only_its_own_initializer_touches_is_reported_although_a_constructor_runs_it()
    {
        var unreached = Unreached("""
            public class Holder { private int _forgotten = 5; public int Used = 1; }
            public static class Program { public static void Main() { System.Console.WriteLine(new Holder().Used); } }
            """);

        Assert.Contains("Holder._forgotten", unreached);
    }

    /// <summary>
    /// The graph makes every field of a test class a dependency of its tests, so an unused one was
    /// never reported (three NodaTime fields maintainers deleted). Released only when nothing names
    /// it: a data source is found by the string an attribute carries, and a test that reads a field
    /// keeps it.
    /// </summary>
    [Fact]
    public void An_unused_field_of_a_test_class_is_reported_unless_an_attribute_names_it_or_a_test_reads_it()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.NUnitShim + """
            namespace NUnit.Framework
            {
                [System.AttributeUsage(System.AttributeTargets.Method, AllowMultiple = true)]
                public class TestCaseSourceAttribute : System.Attribute { public TestCaseSourceAttribute(string name) { } }
            }
            namespace App.Tests
            {
                public class SampleTests
                {
                    internal static readonly int[] NamedData = { 1 };
                    internal static readonly int[] ReadData = { 2 };
                    internal static readonly int[] Forgotten = { 3 };

                    [NUnit.Framework.Test]
                    [NUnit.Framework.TestCaseSource("NamedData")]
                    public void Reads(int value) => System.GC.KeepAlive(ReadData);
                }
            }
            """);
        var graph = CompilationHarness.BuildGraph(compilation);
        var tests = new Tia.Frameworks.TestDiscoverer().Discover(compilation, "App.Tests", Tia.Core.Model.TestFramework.NUnit, graph);
        var roots = tests.SelectMany(test => new[] { test.SymbolKey, test.ClassKey }).ToList();

        var named = TestClassFields.NamesGivenToAttributes([compilation]);
        var released = TestClassFields.Unnamed(compilation, named).ToHashSet(StringComparer.Ordinal);

        var kept = Reachability.Sweep(graph, roots).Unreached.Select(node => node.DisplayName).Where(name => name.StartsWith("SampleTests.", StringComparison.Ordinal));
        var releasing = Reachability.Sweep(graph, roots, released).Unreached.Select(node => node.DisplayName).Where(name => name.StartsWith("SampleTests.", StringComparison.Ordinal));

        Assert.Empty(kept);
        Assert.Equal(["SampleTests.Forgotten"], releasing);
    }

    [Fact]
    public void A_member_the_runtime_calls_through_an_interface_outside_the_solution_lives_with_its_type()
    {
        // Nothing calls Dispose or ToString here, and nothing in source could: `using` and string
        // formatting go through System.IDisposable and System.Object.
        var unreached = Unreached("""
            public sealed class Handle : System.IDisposable
            {
                public void Dispose() { }
                public override string ToString() => "handle";
                public void Unused() { }
            }
            public sealed class Never : System.IDisposable
            {
                public void Dispose() { }
            }
            public static class Program
            {
                public static void Main() => System.GC.KeepAlive(new Handle());
            }
            """);

        Assert.Equal(["Handle.Unused()", "Never"], unreached);
    }

    [Fact]
    public void A_record_is_not_reported_for_the_members_the_compiler_wrote_into_it()
    {
        // Y is never read in source, and is still not a finding: the record's equality and its
        // printed form read it, and both are reachable from outside through System.Object.
        var unreached = Unreached("""
            public sealed record Point(int X, int Y)
            {
                public int Sum() => X + Y;
            }
            public static class Program
            {
                public static int Main() => new Point(1, 2).X;
            }
            """);

        Assert.Equal(["Point.Sum()"], unreached);
    }

    [Fact]
    public void A_type_handed_to_an_assembly_level_attribute_is_live()
    {
        var unreached = Unreached("""
            [assembly: Starts(typeof(App))]

            [System.AttributeUsage(System.AttributeTargets.Assembly)]
            public sealed class StartsAttribute : System.Attribute
            {
                public StartsAttribute(System.Type type) { }
            }
            public static class App
            {
                public static void Configure() { }
            }
            public static class Program
            {
                public static void Main() { }
            }
            """);

        Assert.Equal(["App.Configure()"], unreached);
    }

    [Fact]
    public void A_librarys_public_members_are_roots_and_what_only_its_internals_use_is_not()
    {
        var unreached = Unreached(
            """
            public class Api
            {
                public void Call() => Helper.Used();
                protected void ForSubclasses() { }
                internal void Forgotten() { }
            }
            internal static class Helper
            {
                public static void Used() { }
                public static void Unused() { }
            }
            """,
            library: true);

        Assert.Equal(["Api.Forgotten()", "Helper.Unused()"], unreached);
    }

    [Fact]
    public void Methods_that_only_call_each_other_are_unreached_although_each_has_a_reference()
    {
        var unreached = Unreached("""
            public static class Program
            {
                public static void Main() => Used();
                private static void Used() { }
                private static void Ping() => Pong();
                private static void Pong() => Ping();
            }
            """);

        Assert.Equal(["Program.Ping()", "Program.Pong()"], unreached);
    }

    [Fact]
    public void An_implementation_is_reached_through_a_call_on_its_interface()
    {
        var unreached = Unreached("""
            public interface IGreeter { string Greet(); string Shout(); }
            public sealed class Greeter : IGreeter
            {
                public string Greet() => "hi";
                public string Shout() => "HI";
                public string Whisper() => "hi";
            }
            public static class Program
            {
                public static void Main() => Run(new Greeter());
                private static void Run(IGreeter greeter) => greeter.Greet();
            }
            """);

        Assert.Equal(["IGreeter.Shout()", "Greeter.Shout()", "Greeter.Whisper()"], unreached);
    }

    [Fact]
    public void A_type_that_is_only_named_keeps_its_constructor_but_not_its_other_members()
    {
        // The shape of a container registration: nothing calls the constructor, and whatever was
        // handed the type is what does.
        var unreached = Unreached("""
            public sealed class Service
            {
                public Service() { }
                public void Work() { }
            }
            public static class Program
            {
                public static void Main() => Register(typeof(Service));
                private static void Register(System.Type type) { }
            }
            """);

        Assert.Equal(["Service.Work()"], unreached);
    }

    [Fact]
    public void An_unreached_type_is_one_finding_and_its_members_are_not_listed_under_it()
    {
        var unreached = Unreached("""
            public sealed class Orphan
            {
                public int Value;
                public void Work() { }
            }
            public static class Program
            {
                public static void Main() { }
            }
            """);

        Assert.Equal(["Orphan"], unreached);
    }

    [Fact]
    public void A_file_compiled_into_two_assemblies_is_dead_only_when_it_is_dead_in_both()
    {
        // The same text, once in a library that calls Helper and once in a test project that does
        // not - a linked source file. Deleting it from the second alone would break the first.
        const string Shared = "internal static class Helper { public static void Run() { } }";
        var library = CompilationHarness.Compile("Lib", ("/repo/Shared.cs", Shared), ("/repo/Api.cs", "public static class Api { public static void Go() => Helper.Run(); }"));
        var tests = CompilationHarness.Compile("Tests", ("/repo/Shared.cs", Shared));
        var graph = CompilationHarness.BuildGraph([library, tests]);

        var roots = CompilationRoots.PublicApi(library);
        var unreached = Reachability.Sweep(graph, roots).Unreached.Select(node => node.DisplayName);

        Assert.DoesNotContain("Helper", unreached);
        Assert.DoesNotContain("Helper.Run()", unreached);
    }

    [Fact]
    public void A_dead_explicit_implementation_is_not_hidden_behind_its_live_sibling_property()
    {
        var compilation = CompilationHarness.Compile(
            "P",
            ("/repo/A.cs", "internal interface IFrom { int Element { get; } } internal sealed class From : IFrom { public int Element { get; set; } int IFrom.Element => 1; } internal static class Program { public static void Main() { _ = new From().Element; } }"));
        var graph = CompilationHarness.BuildGraph([compilation]);

        var unreached = Reachability.Sweep(graph, Reachability.EntryPoints(graph)).Unreached.Select(node => node.Key);

        Assert.Contains(unreached, key => key.Contains("IFrom#Element", StringComparison.Ordinal));
    }

    [Fact]
    public void A_base_class_method_that_satisfies_an_interface_of_the_derived_type_is_kept()
    {
        var compilation = CompilationHarness.Compile(
            "P",
            ("/repo/A.cs", "internal class Base { public void Dispose() { } } internal sealed class Derived : Base, System.IDisposable { } internal static class Program { public static void Main() { using var d = new Derived(); } }"));
        var graph = CompilationHarness.BuildGraph([compilation]);

        var roots = Reachability.EntryPoints(graph).Concat(CompilationRoots.ExternalInterfaceImplementations(compilation));
        var unreached = Reachability.Sweep(graph, roots).Unreached.Select(node => node.DisplayName);

        Assert.DoesNotContain("Base.Dispose()", unreached);
    }

    [Fact]
    public void An_explicit_implementation_of_an_interface_outside_the_solution_is_kept()
    {
        var compilation = CompilationHarness.Compile(
            "P",
            ("/repo/A.cs", "public struct Point : System.IFormattable { string System.IFormattable.ToString(string format, System.IFormatProvider provider) => \"\"; } internal static class Program { public static void Main() { _ = default(Point); } }"));
        var graph = CompilationHarness.BuildGraph([compilation]);

        var roots = Reachability.EntryPoints(graph).Concat(CompilationRoots.ExternalInterfaceImplementations(compilation)).Concat(CompilationRoots.PublicApi(compilation));
        var unreached = Reachability.Sweep(graph, roots).Unreached.Select(node => node.Key);

        Assert.DoesNotContain(unreached, key => key.Contains("ToString", StringComparison.Ordinal));
    }

    [Fact]
    public void A_type_that_only_feeds_a_folded_constant_to_an_assembly_attribute_is_live()
    {
        var unreached = Unreached("""
            [assembly: System.Reflection.AssemblyMetadata("key", "a" + Keys.Suffix)]
            internal static class Keys { internal const string Suffix = "b"; }
            internal static class Forgotten { }
            public static class Program { public static void Main() { } }
            """);

        Assert.Equal(["Forgotten"], unreached);
    }

    [Fact]
    public void Half_of_an_operator_pair_is_never_reported_while_the_other_half_is_used()
    {
        var compilation = CompilationHarness.CompileValid("""
            internal readonly struct Id
            {
                public static bool operator ==(Id a, Id b) => true;
                public static bool operator !=(Id a, Id b) => false;
                public override bool Equals(object? o) => true;
                public override int GetHashCode() => 0;
            }
            public static class Program { public static bool Main() => default(Id) == default(Id); }
            """);
        var graph = CompilationHarness.BuildGraph(compilation);
        var roots = Reachability.EntryPoints(graph).Concat(CompilationRoots.PairedOperators(compilation));

        Assert.DoesNotContain(Reachability.Sweep(graph, roots).Unreached, node => node.DisplayName.Contains("operator", StringComparison.Ordinal));
    }

    [Fact]
    public void A_partial_method_declaration_implemented_in_another_file_is_never_reported()
    {
        var compilation = CompilationHarness.Compile(
            "TestAsm",
            ("/repo/Catalog.cs", "internal static partial class Catalog { internal static void Touch() { } private static partial bool TryResolve(string owner, out int value); }"),
            ("/repo/Catalog.g.cs", "internal static partial class Catalog { private static partial bool TryResolve(string owner, out int value) { value = 0; return true; } }"),
            ("/repo/Program.cs", "public static class Program { public static void Main() => Catalog.Touch(); }"));
        var graph = CompilationHarness.BuildGraph(compilation);

        var without = Reachability.Sweep(graph, Reachability.EntryPoints(graph));
        var with = Reachability.Sweep(graph, Reachability.EntryPoints(graph).Concat(CompilationRoots.PartialMethodDeclarations(compilation)));

        Assert.Contains(without.Unreached, node => node.DisplayName.Contains("TryResolve", StringComparison.Ordinal) && node.FilePath!.EndsWith("Catalog.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(with.Unreached, node => node.DisplayName.Contains("TryResolve", StringComparison.Ordinal) && node.FilePath!.EndsWith("Catalog.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void A_collection_definition_a_test_runner_finds_by_attribute_is_never_reported()
    {
        var compilation = CompilationHarness.Compile(
            "TestAsm",
            ("/repo/Xunit.cs", "namespace Xunit { public sealed class CollectionDefinitionAttribute : System.Attribute { public CollectionDefinitionAttribute(string name) { } } }"),
            ("/repo/Collection.cs", "[Xunit.CollectionDefinition(\"Database\")] internal sealed class DatabaseCollection { }"),
            ("/repo/Program.cs", "public static class Program { public static void Main() { } }"));
        var graph = CompilationHarness.BuildGraph(compilation);

        var without = Reachability.Sweep(graph, Reachability.EntryPoints(graph));
        var with = Reachability.Sweep(graph, Reachability.EntryPoints(graph).Concat(CompilationRoots.ReflectionDiscoveredTypes(compilation)));

        Assert.Contains(without.Unreached, node => node.DisplayName == "DatabaseCollection");
        Assert.DoesNotContain(with.Unreached, node => node.DisplayName == "DatabaseCollection");
    }

    private static (Tia.Core.Model.ImpactGraph Graph, ReachabilityResult Result) Sweep(string source)
    {
        var graph = CompilationHarness.BuildGraph(CompilationHarness.CompileValid(source));
        return (graph, Reachability.Sweep(graph, Reachability.EntryPoints(graph)));
    }

    [Fact]
    public void The_chain_to_a_live_method_runs_from_the_entry_point_through_each_call()
    {
        var (graph, result) = Sweep("""
            public static class Program
            {
                public static void Main() => Middle();
                private static void Middle() => Leaf();
                private static void Leaf() { }
            }
            """);
        var leaf = graph.Nodes.Values.Single(node => node.DisplayName == "Program.Leaf()");

        var names = result.Chain(leaf.Key).Select(step => graph.Nodes[step.Key].DisplayName);

        Assert.Equal(["Program.Main()", "Program.Middle()", "Program.Leaf()"], names);
        Assert.Equal([null, "uses", "uses"], result.Chain(leaf.Key).Select(step => step.Why));
    }

    [Fact]
    public void A_method_nothing_reaches_has_no_chain()
    {
        var (graph, result) = Sweep("""
            public static class Program
            {
                public static void Main() { }
                private static void Forgotten() { }
            }
            """);
        var forgotten = graph.Nodes.Values.Single(node => node.DisplayName == "Program.Forgotten()");

        Assert.Empty(result.Chain(forgotten.Key));
    }
}
