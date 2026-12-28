using Microsoft.CodeAnalysis.CSharp;
using Tia.Core.Analysis;
using Tia.Core.Diff;
using Tia.Core.Model;
using Tia.Core.Safety;
using Tia.Frameworks;

namespace Tia.Core.Tests;

public sealed class SafetyModelTests
{
    [Theory]
    [InlineData("src/App/App.csproj")]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Packages.props")]
    [InlineData("global.json")]
    [InlineData("NuGet.config")]
    [InlineData(".editorconfig")]
    [InlineData("src/packages.lock.json")]
    [InlineData("tia.sln")]
    [InlineData("build/Common.targets")]
    [InlineData("test.runsettings")]
    [InlineData("tests/App.Tests/ci.runsettings")]
    [InlineData(".globalconfig")]
    [InlineData("eng/analyzers.globalconfig")]
    [InlineData("testconfig.json")]
    [InlineData("tests/App.Tests/App.Tests.testconfig.json")]
    [InlineData("tests/App.Tests/xunit.runner.json")]
    public void Build_inputs_force_a_full_run(string path)
    {
        Assert.NotNull(FullRunTriggers.Match(path));
    }

    [Theory]
    [InlineData("src/App/Widget.cs")]
    [InlineData("README.md")]
    [InlineData("tests/data/sample.json")]
    [InlineData("src/App/appsettings.json")]
    [InlineData("tests/data/runsettings.md")]
    public void Ordinary_files_do_not(string path)
    {
        Assert.Null(FullRunTriggers.Match(path));
    }

    [Fact]
    public void The_reason_names_the_file_that_triggered_it()
    {
        var reasons = FullRunTriggers.Scan([
            new ChangedFile { Path = "src/App/App.csproj", Kind = FileChangeKind.Modified },
            new ChangedFile { Path = "src/App/Widget.cs", Kind = FileChangeKind.Modified },
        ]);

        Assert.Contains("src/App/App.csproj", Assert.Single(reasons));
    }

    [Theory]
    [InlineData("tests/data/fixture.json", true)]
    [InlineData("src/App/Strings.resx", true)]
    [InlineData("tests/data/seed.sql", true)]
    // An extension nobody would put on a list. NodaTime's embedded time zone database is .nzd,
    // its tests assert the version it carries, and while this rule was an allow-list of known
    // data formats a TZDB update selected nothing at all.
    [InlineData("src/NodaTime/TimeZones/Tzdb.nzd", true)]
    [InlineData("src/App/model.onnx", true)]
    [InlineData("src/App/Widget.cs", false)]
    [InlineData("src/App/Widget.CS", false)]
    public void Non_source_content_widens_rather_than_bailing(string path, bool widens)
    {
        Assert.Equal(widens, ContentFileRules.IsWideningContent(path));
    }

    [Theory]
    [InlineData("var found = System.Type.GetType(name);")]
    [InlineData("var o = System.Activator.CreateInstance(t);")]
    [InlineData("var m = t.GetMethod(\"Run\"); m.Invoke(null, null);")]
    [InlineData("dynamic d = value;")]
    // The null-conditional forms are a different syntax node from a member access.
    [InlineData("var m = t?.GetMethod(\"Run\"); m?.Invoke(null, null);")]
    [InlineData("t?.GetMethod(\"Run\")?.Invoke(null, null);")]
    // A call brought in by `using static` has no receiver to read at all.
    [InlineData("var o = CreateInstance(t);")]
    [InlineData("var o = CreateInstance<Probe>();")]
    [InlineData("var found = Load(\"A\");")]
    [InlineData("var found = Load(\"A\").GetType(\"Foo\");")]
    [InlineData("var found = (t?.Assembly)!.GetType(\"Foo\");")]
    [InlineData("var found = t?.Assembly!.GetType(\"Foo\");")]
    [InlineData("Func<Type, object?> make = CreateInstance; make(t);")]
    [InlineData("var found = t?.Assembly?.GetType(\"Foo\");")]
    [InlineData("var made = new[] { t }.Select(CreateInstance).ToList();")]
    public void Reflection_is_detected(string statement)
    {
        var compilation = CompilationHarness.CompileValid($$"""
            using System;
            using System.Reflection;
            using System.Linq;
            using static System.Activator;
            using static System.Reflection.Assembly;
            public class Probe
            {
                public void Run(string name, Type? t, object value) { {{statement}} }
            }
            """);

        Assert.NotEmpty(ReflectionScanner.Scan(compilation.GetSemanticModel(compilation.SyntaxTrees[0])));
    }

    [Fact]
    public void Naming_a_reflection_member_in_nameof_is_not_reflection()
    {
        var compilation = CompilationHarness.CompileValid("""
            using static System.Activator;
            public class Probe
            {
                public string Name() => nameof(CreateInstance);
            }
            """);

        Assert.Empty(ReflectionScanner.Scan(compilation.GetSemanticModel(compilation.SyntaxTrees[0])));
    }

    [Fact]
    public void Two_members_that_reflect_alike_on_one_line_are_both_found()
    {
        var compilation = CompilationHarness.CompileValid("""
            using System;
            public class Probe
            {
                void One(Type a) { a?.GetMethod("Pos"); } void Two(Type b) { b?.GetMethod("Neg"); }
            }
            """);

        var owners = ReflectionScanner.Scan(compilation.GetSemanticModel(compilation.SyntaxTrees[0])).Select(f => f.OwningMemberKey).ToList();

        Assert.Equal(2, owners.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Ordinary_code_is_not_flagged_as_reflection()
    {
        var compilation = CompilationHarness.CompileValid("""
            public class Probe
            {
                public int GetMethod(int a) => a;
                public int Run(int a, int b) => GetMethod(a) + b;
                public int Maybe(Probe? other) => other?.GetMethod(1) ?? 0;
            }
            """);

        Assert.Empty(ReflectionScanner.Scan(compilation.GetSemanticModel(compilation.SyntaxTrees[0])));
    }

    [Fact]
    public void A_deleted_member_widens_to_its_declaring_type()
    {
        // The new tree has no trace of Removed(), and every caller still compiles, so nothing but
        // the old side can surface this change.
        const string current = """
            namespace App
            {
                public class Widget
                {
                    public int Kept() => 1;
                }
            }
            """;

        const string atBase = """
            namespace App
            {
                public class Widget
                {
                    public int Kept() => 1;
                    public int Removed() => 2;
                }
            }
            """;

        var compilation = CompilationHarness.Compile(current);
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(6, 6)], "App", "Widget.cs");

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Widget"), changed.Keys);
    }

    [Theory]
    // Only the header line of a multi-line override changes: it becomes an overload.
    [InlineData("public string Run(int n)", "public override string Run()", 6, 6)]
    // The override is replaced in place by another member; git keeps its braces as context, so
    // the old side shows two one-line ranges and neither covers the member.
    [InlineData("public string Other()", "public override string Run()", 6, 6)]
    public void A_removed_override_reaches_the_callers_that_now_bind_to_the_base_class(
        string currentHeader, string oldHeader, int from, int to)
    {
        // Deleting `override Run()` leaves `Run(int)` matching the name, so the old side used to
        // mark only that survivor and never reached the callers bound to Base.Run().
        var current = $$"""
            namespace App
            {
                public class Base { public virtual string Run() => "b"; }
                public class Derived : Base
                {
                    {{currentHeader}}
                    {
                        return "d";
                    }
                    public string Run(int n) => "d";
                }
            }
            """;
        var atBase = $$"""
            namespace App
            {
                public class Base { public virtual string Run() => "b"; }
                public class Derived : Base
                {
                    {{oldHeader}}
                    {
                        return "d";
                    }
                    public string Run(int n) => "d";
                }
            }
            """;

        var compilation = CompilationHarness.Compile(current);
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(from, to)], "App", "Derived.cs", current);

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Derived"), changed.Keys);
    }

    /// <summary>
    /// An initializer runs in the constructors, so what it calls is connected to whoever creates the
    /// type through an edge the new declaration carries. When the initializer is gone there is no
    /// declaration left to carry it, and the old side has to say the type changed. Changing the
    /// initializer's value leaves the new declaration carrying the edge, so that stays a member change.
    /// </summary>
    [Theory]
    [InlineData("public int F = Seed.Make();", "public int F;", true)]
    [InlineData("public int P { get; } = Seed.Make();", "public int P => 3;", true)]
    [InlineData("public static int S = Seed.Make();", "public const int S = 1;", true)]
    [InlineData("public event System.Func<int> E = Seed.Make;", "public event System.Func<int> E;", true)]
    [InlineData("public int F = Seed.Make();", "public int F = 3;", false)]
    // A local of the same name in a method of the type is not the field.
    [InlineData("public int F = Seed.Make(); public int Sum() { int F = 0; return F; }", "public int F; public int Sum() { int F = 0; return F; }", true)]
    // The initializer now runs in the instance constructors, not the static one.
    [InlineData("public static int S = Seed.Make();", "public int S = Seed.Make();", true)]
    public void Removing_an_initializer_widens_the_old_side_to_the_type(string old, string current, bool widens)
    {
        string Source(string member) => $$"""
            namespace App
            {
                public static class Seed { public static int Make() => 1; }
                public class Holder
                {
                    {{member}}
                }
            }
            """;

        var compilation = CompilationHarness.Compile(Source(current));
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        var changed = new OldSideResolver(index).Resolve(Source(old), [new LineRange(6, 6)], "App", "Holder.cs", Source(current));

        Assert.Equal(widens, changed.Keys.Contains(CompilationHarness.KeyOf(compilation, "App.Holder")));
    }

    [Fact]
    public void Editing_a_body_does_not_widen_to_the_type_while_the_member_header_is_unchanged()
    {
        // The old side widens to the type when a header changed, because a caller may now bind to
        // something else. A one-line body edit changes no header, so it stays a member change.
        const string current = """
            namespace App
            {
                public class Base { public virtual int Run() => 1; }
                public class Derived : Base
                {
                    public override int Run() => 3;
                    public int Run(int n) => 2;
                }
            }
            """;
        var atBase = current.Replace("=> 3;", "=> 4;", StringComparison.Ordinal);

        var compilation = CompilationHarness.Compile(current);
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(6, 6)], "App", "Derived.cs", current);

        Assert.DoesNotContain(CompilationHarness.KeyOf(compilation, "App.Derived"), changed.Keys);
    }

    [Theory]
    // `Box<T>` in the same file has the same header, which must not vouch for `Box`.
    [InlineData(
        "namespace App { public class Box { public override string ToString() => \"d\"; public string ToString(int n) => \"d\"; } public class Box<T> { public override string ToString() => \"g\"; public string ToString(int n) => \"g\"; } }",
        "namespace App { public class Box { public string ToString(int n) => \"d\"; } public class Box<T> { public override string ToString() => \"g\"; public string ToString(int n) => \"g\"; } }",
        "App.Box")]
    // The same type name in another namespace of the file must not vouch either.
    [InlineData(
        "namespace N1 { public class B { public virtual string Run() => \"b\"; } public class D : B { public override string Run() => \"d\"; public string Run(int n) => \"n\"; } } namespace N2 { public class D : N1.B { public override string Run() => \"d\"; public string Run(int n) => \"n\"; } }",
        "namespace N1 { public class B { public virtual string Run() => \"b\"; } public class D : B { public string Run(int n) => \"n\"; } } namespace N2 { public class D : N1.B { public override string Run() => \"d\"; public string Run(int n) => \"n\"; } }",
        "N1.D")]
    // An interface member has no body, but it overloads like any other method.
    [InlineData(
        "namespace App { public interface I { int Get(int i); string Get(string k); } }",
        "namespace App { public interface I { int Get(int i); } }",
        "App.I")]
    public void A_header_that_is_gone_is_not_vouched_for_by_a_look_alike(string atBase, string current, string type)
    {
        var compilation = CompilationHarness.Compile(current);
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        // One line in the source, so any range names it; the member that went is on that line.
        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(1, 1)], "App", "File.cs", current);

        Assert.Contains(CompilationHarness.KeyOf(compilation, type), changed.Keys);
    }

    [Fact]
    public void A_removed_operator_does_not_hide_a_type_header_edit_in_the_same_range()
    {
        const string current = """
            namespace App
            {
                public struct Money { public static Money operator +(Money a, Money b) => b; }
                public class Child : Second { }
                public class First { public string Run() => "1"; }
                public class Second { public string Run() => "2"; }
            }
            """;
        var atBase = current
            .Replace("=> b;", "=> a;", StringComparison.Ordinal)
            .Replace("Child : Second", "Child : First", StringComparison.Ordinal);

        var compilation = CompilationHarness.Compile(current);
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(3, 4)], "App", "Money.cs", current);

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Child"), changed.Keys);
    }

    [Fact]
    public void A_removed_indexer_beside_an_edited_member_still_reaches_the_type()
    {
        const string current = """
            namespace App
            {
                public class Box
                {
                    public int X => 2;
                }
            }
            """;
        const string atBase = """
            namespace App
            {
                public class Box
                {
                    public int this[int i] => 2;
                    public int X => 1;
                }
            }
            """;

        var compilation = CompilationHarness.Compile(current);
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(5, 6)], "App", "Box.cs");

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Box"), changed.Keys);
    }

    [Fact]
    public void A_deleted_type_widens_to_the_whole_project()
    {
        const string current = "namespace App { public class Kept { } }";
        const string atBase = """
            namespace App
            {
                public class Kept { }
                public class Removed { public int Value() => 1; }
            }
            """;

        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(CompilationHarness.Compile(current), "App"), "App");

        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(4, 4)], "App", "Removed.cs");

        Assert.Contains(changed.ProjectWide, c => c.Cause == ProjectWideCause.DeletedType);
    }

    [Fact]
    public void A_removed_override_is_found_through_the_old_side()
    {
        // Deleting an override silently redirects dispatch to the base implementation. Nothing in
        // the new tree marks it, and every caller still compiles.
        const string current = """
            namespace App
            {
                public class Base { public virtual int Value() => 1; }
                public class Derived : Base { }
            }
            """;

        const string atBase = """
            namespace App
            {
                public class Base { public virtual int Value() => 1; }
                public class Derived : Base { public override int Value() => 2; }
            }
            """;

        var compilation = CompilationHarness.Compile(current);
        var index = SourceTypeIndex.FromGraph(CompilationHarness.BuildGraph(compilation, "App"), "App");

        var changed = new OldSideResolver(index).Resolve(atBase, [new LineRange(4, 4)], "App", "Derived.cs");

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Derived"), changed.Keys);
    }

    [Theory]
    [InlineData("xunit.v3.core", TestFramework.XUnitV3)]
    [InlineData("xunit.core", TestFramework.XUnitV2)]
    [InlineData("nunit.framework", TestFramework.NUnit)]
    [InlineData("Microsoft.VisualStudio.TestPlatform.TestFramework", TestFramework.MSTest)]
    [InlineData("MSTest.TestFramework", TestFramework.MSTest)]
    [InlineData("TUnit.Core", TestFramework.TUnit)]
    [InlineData("Newtonsoft.Json", TestFramework.Unknown)]
    public void Frameworks_are_detected_from_referenced_assemblies(string assembly, TestFramework expected)
    {
        Assert.Equal(expected, FrameworkDetector.DetectFramework([assembly, "System.Runtime"]));
    }

    [Fact]
    public void TUnit_is_always_on_the_testing_platform()
    {
        Assert.Equal(TestRunner.MicrosoftTestingPlatform,
            FrameworkDetector.DetectRunner(TestFramework.TUnit, ["TUnit.Core"], new Dictionary<string, string>()));
    }

    [Fact]
    public void Opting_into_the_testing_platform_switches_the_runner()
    {
        var properties = new Dictionary<string, string> { ["TestingPlatformDotnetTestSupport"] = "true" };

        Assert.Equal(TestRunner.MicrosoftTestingPlatform,
            FrameworkDetector.DetectRunner(TestFramework.XUnitV3, ["xunit.v3.core"], properties));
    }

    [Fact]
    public void The_vstest_bridge_is_the_default_for_xunit_v3()
    {
        Assert.Equal(TestRunner.VsTest, FrameworkDetector.DetectRunner(
            TestFramework.XUnitV3,
            ["xunit.v3.core", "Microsoft.VisualStudio.TestPlatform.ObjectModel"],
            new Dictionary<string, string>()));
    }

    [Fact]
    public void Binding_keeps_a_library_s_own_lookalike_out_of_the_reflection_set()
    {
        // FluentValidation's expression.GetMember() extension is not Type.GetMember, and treating
        // it as reflection widened whole projects for nothing.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public static class Extensions
                {
                    public static string GetMember(this string value) => value;
                }

                public class Consumer
                {
                    public string Use(string value) => value.GetMember();
                }
            }
            """);

        var model = compilation.GetSemanticModel(compilation.SyntaxTrees[0]);

        Assert.Empty(ReflectionScanner.Scan(model));
    }

    [Fact]
    public void Real_reflection_still_survives_binding()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Probe
                {
                    public object? Make(string name) => System.Activator.CreateInstance(System.Type.GetType(name)!);
                }
            }
            """);

        var model = compilation.GetSemanticModel(compilation.SyntaxTrees[0]);

        Assert.NotEmpty(ReflectionScanner.Scan(model));
    }

    [Fact]
    public void A_finding_names_the_member_that_holds_it()
    {
        // Naming the member is what lets the caller seed *it* rather than widening the whole
        // project. It is not a filter on whether to seed at all - every reflecting member in the
        // solution is seeded, reached or not, because one nothing reaches is exactly the case a
        // static walk cannot otherwise notice.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Probe
                {
                    public int Clean() => 1;
                    public object? Reflective(string name) => System.Activator.CreateInstance(System.Type.GetType(name)!);
                }
            }
            """);

        var model = compilation.GetSemanticModel(compilation.SyntaxTrees[0]);
        var finding = ReflectionScanner.Scan(model)[0];

        Assert.Equal(CompilationHarness.KeyOf(compilation, "App.Probe", "Reflective"), finding.OwningMemberKey);
    }

    [Fact]
    public void A_constant_in_a_new_file_does_not_widen()
    {
        // Nothing could have referenced it before the file existed, so no caller can be carrying
        // an inlined copy of an older value.
        const string source = """
            namespace App
            {
                public class BelarusianLanguage
                {
                    public const string Culture = "be";
                }
            }
            """;

        var compilation = CompilationHarness.Compile(source);
        var model = compilation.GetSemanticModel(compilation.SyntaxTrees[0]);

        var added = new ChangedSymbolResolver().Resolve(model, [new LineRange(5, 5)], "App", isNewFile: true);
        var modified = new ChangedSymbolResolver().Resolve(model, [new LineRange(5, 5)], "App", isNewFile: false);

        Assert.Empty(added.ProjectWide);
        Assert.Contains(modified.ProjectWide, c => c.Cause == ProjectWideCause.ConstantInlining);
    }
}
