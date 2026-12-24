using Tia.Core.Analysis;
using Tia.Core.Model;
using Tia.Frameworks;

namespace Tia.Core.Tests;

public sealed class TestDiscoveryTests
{
    [Fact]
    public void Facts_and_theories_are_discovered()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public class WidgetTests
                {
                    [Xunit.Fact] public void Works() { }
                    [Xunit.Theory][Xunit.InlineData(1)] public void WorksWith(int value) { }
                    public void NotATest() { }
                }
            }
            """);

        var tests = new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2);

        Assert.Equal(["App.Tests.WidgetTests.Works", "App.Tests.WidgetTests.WorksWith"],
            tests.Select(t => t.FullyQualifiedName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Parameterized_tests_are_selected_whole()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public class WidgetTests
                {
                    [Xunit.Theory][Xunit.InlineData(1)][Xunit.InlineData(2)] public void Cases(int value) { }
                }
            }
            """);

        var test = Assert.Single(new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2));

        Assert.True(test.IsParameterized);
    }

    [Fact]
    public void An_attribute_derived_from_Fact_still_counts()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public class IntegrationFactAttribute : Xunit.FactAttribute { }
                public class WidgetTests { [IntegrationFact] public void Works() { } }
            }
            """);

        Assert.Single(new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2));
    }

    [Fact]
    public void Tests_inherited_from_a_base_class_are_reported_against_the_concrete_class()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public abstract class SharedTests { [Xunit.Fact] public void Shared() { } }
                public class SqlTests : SharedTests { }
                public class MemoryTests : SharedTests { }
            }
            """);

        var tests = new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2);

        Assert.Equal(["App.Tests.MemoryTests.Shared", "App.Tests.SqlTests.Shared"],
            tests.Select(t => t.FullyQualifiedName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_constructor_of_a_test_class_reaches_every_test_in_it()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public class WidgetTests
                {
                    private readonly int _value;
                    public WidgetTests() { _value = 1; }
                    [Xunit.Fact] public void A() { }
                    [Xunit.Fact] public void B() { }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2, graph);

        var constructor = CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", ".ctor");
        var impacted = new ImpactSelector().Traverse(graph, [constructor]).Impacted;

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", "A"), impacted);
        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", "B"), impacted);
    }

    [Fact]
    public void An_NUnit_fixture_the_runner_names_with_arguments_is_flagged()
    {
        // The runner reports Ns.Cls(1).Method and Ns.Gen<Int32>.Method for these, so a filter has
        // to name them differently from a plain class - and the attribute is inherited.
        var compilation = CompilationHarness.CompileValid(CompilationHarness.NUnitShim + """
            namespace NUnit.Framework
            {
                [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
                public class TestFixtureAttribute : System.Attribute { public TestFixtureAttribute(params object[] arguments) { } public System.Type[] TypeArgs { get; set; } }
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public class TestFixtureSourceAttribute : System.Attribute { public TestFixtureSourceAttribute(string name) { } }
            }
            namespace App.Tests
            {
                public class Plain { [NUnit.Framework.Test] public void M() { } }
                [NUnit.Framework.TestFixture] public class Marked { [NUnit.Framework.Test] public void M() { } }
                [NUnit.Framework.TestFixture(1)] public class WithArguments { public WithArguments(int x) { } [NUnit.Framework.Test] public void M() { } }
                [NUnit.Framework.TestFixtureSource("Cases")] public class FromSource { public static object[] Cases = { }; [NUnit.Framework.Test] public void M() { } }
                [NUnit.Framework.TestFixture(typeof(int))] public class Generic<T> { [NUnit.Framework.Test] public void M() { } }
                public class Derived : WithArguments { public Derived() : base(2) { } }
                // Its own arguments are passed to base(...), which the usage site does not show.
                public class OneAttribute : NUnit.Framework.TestFixtureAttribute { public OneAttribute() : base(1) { } }
                [One] public class CustomAttribute { public CustomAttribute(int x) { } [NUnit.Framework.Test] public void M() { } }
            }
            """);

        var tests = new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.NUnit);

        Assert.Equal(
            ["App.Tests.CustomAttribute", "App.Tests.Derived", "App.Tests.FromSource", "App.Tests.Generic`1", "App.Tests.WithArguments"],
            [.. tests.Where(t => t.IsParameterizedFixture).Select(t => t.Namespace + "." + t.ClassName).Order(StringComparer.Ordinal)]);
    }

    [Fact]
    public void An_NUnit_SetUp_method_reaches_every_test_in_the_class()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.NUnitShim + """
            namespace App.Tests
            {
                public class WidgetTests
                {
                    [NUnit.Framework.SetUp] public void Prepare() { }
                    [NUnit.Framework.Test] public void Works() { }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.NUnit, graph);

        var setUp = CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", "Prepare");
        var impacted = new ImpactSelector().Traverse(graph, [setUp]).Impacted;

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", "Works"), impacted);
    }

    [Fact]
    public void A_change_reached_only_through_the_second_overload_of_a_test_still_selects_it()
    {
        // The shape NodaTime's SimpleWeekYearRuleTest has: two [Test] methods sharing a name, and
        // only the second one calls the code that changed. Discovery kept the first overload by
        // name and never saw the second, so a mutation in FromCalendarWeekRule failed 78 test
        // cases that the selection left out.
        var compilation = CompilationHarness.CompileValid(CompilationHarness.NUnitShim + """
            namespace App
            {
                public static class Rules { public static int FromCalendar(int rule) => rule + 4; }
            }
            namespace App.Tests
            {
                public class RuleTests
                {
                    [NUnit.Framework.TestCase(2015)] public void WeeksIn(int year) { }
                    [NUnit.Framework.Test] public void WeeksIn(string calendar, int rule) { App.Rules.FromCalendar(rule); }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var test = Assert.Single(new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.NUnit, graph));

        var changed = CompilationHarness.KeyOf(compilation, "App.Rules", "FromCalendar");
        var impacted = new ImpactSelector().Traverse(graph, [changed]).Impacted;

        Assert.Equal("App.Tests.RuleTests.WeeksIn", test.FullyQualifiedName);
        Assert.Contains(test.SymbolKey, impacted);
    }

    [Fact]
    public void A_helper_declared_before_a_test_of_the_same_name_does_not_hide_the_test()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public class WidgetTests
                {
                    private static void Works(int value) { }
                    [Xunit.Fact] public void Works() => Works(1);
                }
            }
            """);

        var test = Assert.Single(new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2));

        Assert.Equal("App.Tests.WidgetTests.Works", test.FullyQualifiedName);
    }

    [Fact]
    public void A_class_fixture_reaches_every_test_in_the_class()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public class DatabaseFixture { public int Connect() => 1; }
                public class WidgetTests : Xunit.IClassFixture<DatabaseFixture>
                {
                    [Xunit.Fact] public void Works() { }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2, graph);

        var fixture = CompilationHarness.KeyOf(compilation, "App.Tests.DatabaseFixture");
        var impacted = new ImpactSelector().Traverse(graph, [fixture]).Impacted;

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", "Works"), impacted);
    }

    [Fact]
    public void Nested_test_classes_use_the_metadata_nesting_separator()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests
            {
                public class Outer
                {
                    public class Inner { [Xunit.Fact] public void Works() { } }
                }
            }
            """);

        var test = Assert.Single(new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV2));

        Assert.Equal("App.Tests.Outer+Inner.Works", test.FullyQualifiedName);
    }

    [Fact]
    public void An_xunit_v3_project_reports_its_tests_as_v3()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.XunitShim + """
            namespace App.Tests { public class T { [Xunit.Fact] public void Works() { } } }
            """);

        var test = Assert.Single(new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.XUnitV3));

        Assert.Equal(TestFramework.XUnitV3, test.Framework);
    }

    [Fact]
    public void MSTest_methods_and_data_rows_are_discovered()
    {
        // MSTest was in the support matrix with nothing behind it: no fixture project and not one
        // test. It shares the VSTest filter dialect with NUnit, which the fixture solution does
        // cover end to end, so what was actually unverified is this - that its attributes are
        // recognised at all.
        var compilation = CompilationHarness.CompileValid(CompilationHarness.MSTestShim + """
            namespace App.Tests
            {
                using Microsoft.VisualStudio.TestTools.UnitTesting;

                [TestClass]
                public class WidgetTests
                {
                    [TestMethod] public void Works() { }
                    [DataTestMethod][DataRow(1)][DataRow(2)] public void Cases(int value) { }
                    public void NotATest() { }
                }
            }
            """);

        var tests = new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.MSTest);

        Assert.Equal(["App.Tests.WidgetTests.Cases", "App.Tests.WidgetTests.Works"],
            tests.Select(t => t.FullyQualifiedName).Order(StringComparer.Ordinal));

        // A data-driven method is one selectable unit, exactly as an xUnit theory is: the filter
        // names the method and the runner expands the rows.
        Assert.Equal(2, tests.Count);
    }

    [Fact]
    public void An_MSTest_initialize_method_reaches_every_test_in_its_class()
    {
        var compilation = CompilationHarness.CompileValid(CompilationHarness.MSTestShim + """
            namespace App.Tests
            {
                using Microsoft.VisualStudio.TestTools.UnitTesting;

                [TestClass]
                public class WidgetTests
                {
                    [TestInitialize] public void Prepare() { }
                    [TestMethod] public void Works() { }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        new TestDiscoverer().Discover(compilation, "App.Tests", TestFramework.MSTest, graph);

        var prepare = CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", "Prepare");
        var impacted = new ImpactSelector().Traverse(graph, [prepare]).Impacted;

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Tests.WidgetTests", "Works"), impacted);
    }
}
