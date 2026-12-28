using Tia.Core.Analysis;
using Tia.Core.Model;

namespace Tia.Core.Tests;

public sealed class ReferenceGraphTests
{
    [Fact]
    public void Callee_reaches_its_caller()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Math { public int Add(int a, int b) => a + b; }
                public class Consumer { public int Use() => new Math().Add(1, 2); }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.Math", "Add"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Consumer", "Use"), impacted);
    }

    [Fact]
    public void Changing_an_interface_member_reaches_every_implementation()
    {
        var compilation = CompilationHarness.CompileValid(Greeters);

        var impacted = Traverse(graph: CompilationHarness.BuildGraph(compilation),
            CompilationHarness.KeyOf(compilation, "App.IGreeter", "Greet"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.English", "Greet"), impacted);
        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.German", "Greet"), impacted);
    }

    [Fact]
    public void Changing_an_implementation_reaches_the_interface_member_it_implements()
    {
        var compilation = CompilationHarness.CompileValid(Greeters);

        var impacted = Traverse(graph: CompilationHarness.BuildGraph(compilation),
            CompilationHarness.KeyOf(compilation, "App.English", "Greet"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.IGreeter", "Greet"), impacted);
    }

    [Fact]
    public void Changing_an_implementation_does_not_reach_its_siblings()
    {
        // Both directions of the interface edge are needed, but composing them asserts something
        // false: what English.Greet returns says nothing about what German.Greet returns. Letting
        // them compose is what makes selection collapse on a polymorphic codebase.
        var compilation = CompilationHarness.CompileValid(Greeters);

        var impacted = Traverse(graph: CompilationHarness.BuildGraph(compilation),
            CompilationHarness.KeyOf(compilation, "App.English", "Greet"));

        Assert.DoesNotContain(CompilationHarness.KeyOf(compilation, "App.German", "Greet"), impacted);
    }

    [Fact]
    public void Changing_an_override_does_not_reach_its_siblings()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public abstract class Shape { public abstract int Area(); }
                public class Square : Shape { public override int Area() => 1; }
                public class Circle : Shape { public override int Area() => 3; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.Square", "Area"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Shape", "Area"), impacted);
        Assert.DoesNotContain(CompilationHarness.KeyOf(compilation, "App.Circle", "Area"), impacted);
    }

    [Fact]
    public void A_caller_that_only_knows_the_interface_is_still_reached_from_a_sibling_free_path()
    {
        // The restriction blocks the immediate downward hop only. Callers of the interface member
        // still have to be reached, because at run time they may dispatch to the changed type.
        var compilation = CompilationHarness.CompileValid(Greeters + """
            namespace App
            {
                public class Caller
                {
                    public string Run(IGreeter greeter) => greeter.Greet();
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.German", "Greet"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Caller", "Run"), impacted);
    }

    [Fact]
    public void A_caller_that_cannot_obtain_the_changed_type_is_not_reached()
    {
        // Both tests call IGreeter.Greet through the service, so both reach the interface member.
        // Only one of them can ever hold an English, so only one can dispatch to it.
        var compilation = CompilationHarness.CompileValid(Greeters + """
            namespace App
            {
                public class Service { public string Run(IGreeter g) => g.Greet(); }

                public class EnglishTests { public string Go() => new Service().Run(new English()); }
                public class GermanTests { public string Go() => new Service().Run(new German()); }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.English", "Greet"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.EnglishTests", "Go"), impacted);
        Assert.DoesNotContain(CompilationHarness.KeyOf(compilation, "App.GermanTests", "Go"), impacted);
    }

    [Fact]
    public void A_type_nothing_constructs_falls_back_to_reaching_every_consumer()
    {
        // Nothing in the solution mentions English, so whatever creates it is invisible - a
        // container registering by convention, a plugin, a deserialiser. A bound drawn from an
        // empty set would exclude every caller, so there is no bound to draw.
        var compilation = CompilationHarness.CompileValid(Greeters + """
            namespace App
            {
                public class Service { public string Run(IGreeter g) => g.Greet(); }
                public class Caller { public string Go(Service s, IGreeter g) => s.Run(g); }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.English", "Greet"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Caller", "Go"), impacted);
    }

    private const string Greeters = """
        namespace App
        {
            public interface IGreeter { string Greet(); }
            public class English : IGreeter { public string Greet() => "hello"; }
            public class German : IGreeter { public string Greet() => "hallo"; }
        }
        """;

    [Fact]
    public void Dependency_injection_needs_no_special_case()
    {
        // The test only ever sees IGreeter; the concrete type is wired up elsewhere. The interface
        // edge is what connects a change in English.Greet to the caller of IGreeter.Greet.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public interface IGreeter { string Greet(); }
                public class English : IGreeter { public string Greet() => "hello"; }
                public class Caller
                {
                    private readonly IGreeter _greeter;
                    public Caller(IGreeter greeter) { _greeter = greeter; }
                    public string Run() => _greeter.Greet();
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.English", "Greet"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Caller", "Run"), impacted);
    }

    [Fact]
    public void Virtual_member_reaches_its_override_and_back()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Base { public virtual int Value() => 1; }
                public class Derived : Base { public override int Value() => 2; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        Assert.Contains(
            CompilationHarness.KeyOf(compilation, "App.Derived", "Value"),
            Traverse(graph, CompilationHarness.KeyOf(compilation, "App.Base", "Value")));

        Assert.Contains(
            CompilationHarness.KeyOf(compilation, "App.Base", "Value"),
            Traverse(graph, CompilationHarness.KeyOf(compilation, "App.Derived", "Value")));
    }

    [Fact]
    public void Base_type_reaches_the_members_of_derived_types()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Base { }
                public class Derived : Base { public int Untouched() => 1; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.Base"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Derived"), impacted);
        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Derived", "Untouched"), impacted);
    }

    [Fact]
    public void Constructed_generics_reduce_to_their_original_definition()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Box<T> { public T? Value; public void Set(T value) { Value = value; } }
                public class Consumer { public void Use() { new Box<int>().Set(3); } }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.Box`1", "Set"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Consumer", "Use"), impacted);
    }

    [Fact]
    public void Property_accessors_are_tracked_as_the_property()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Config { public int Retries { get; set; } }
                public class Consumer { public int Use(Config c) => c.Retries; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.Config", "Retries"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Consumer", "Use"), impacted);
    }

    [Fact]
    public void Edges_cross_project_boundaries()
    {
        var library = CompilationHarness.CompileValid("""
            namespace Lib { public class Service { public int Compute() => 42; } }
            """, assemblyName: "Lib", path: "/repo/lib/Service.cs");

        var consumer = CompilationHarness.Compile("App", ("/repo/app/Consumer.cs", """
            namespace App { public class Consumer { public int Use() => new Lib.Service().Compute(); } }
            """)).AddReferences(library.ToMetadataReference());

        var graph = CompilationHarness.BuildGraph([library, consumer]);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(library, "Lib.Service", "Compute"));

        Assert.Contains(CompilationHarness.KeyOf(consumer, "App.Consumer", "Use"), impacted);
    }

    [Fact]
    public void Attribute_class_reaches_the_symbols_it_annotates()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class MarkAttribute : System.Attribute { public int Order; }
                [Mark(Order = 1)] public class Annotated { public int Value() => 1; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var impacted = Traverse(graph, CompilationHarness.KeyOf(compilation, "App.MarkAttribute"));

        Assert.Contains(CompilationHarness.KeyOf(compilation, "App.Annotated"), impacted);
    }

    [Fact]
    public void Traversal_records_the_path_that_explain_replays()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public interface IStore { int Read(); }
                public class Store : IStore { public int Read() => 1; }
                public class Service { public int Load(IStore s) => s.Read(); }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);
        var seed = CompilationHarness.KeyOf(compilation, "App.Store", "Read");
        var traversal = new ImpactSelector().Traverse(graph, [seed]);

        var path = traversal.PathTo(CompilationHarness.KeyOf(compilation, "App.Service", "Load"));

        Assert.Equal(seed, path[0].Key);
        Assert.Contains(path, step => step.IncomingEdge.HasFlag(EdgeKind.ImplementationToInterface));
        Assert.Equal(CompilationHarness.KeyOf(compilation, "App.Service", "Load"), path[^1].Key);
    }

    private static IReadOnlySet<string> Traverse(ImpactGraph graph, params string[] seeds) =>
        new ImpactSelector().Traverse(graph, seeds).Impacted;

    [Fact]
    public void An_interpolated_value_reaches_the_ToString_it_will_call()
    {
        // Nothing in $"{value}" names Widget.ToString - the interpolation binds to the handler's
        // AppendFormatted, and the call to the value's own formatting happens inside it. The
        // NodaTime gate found this the hard way: ZoneInterval.ToString formats an Instant, so
        // breaking the Instant pattern parser broke it, and no edge connected the two.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Widget { public override string ToString() => "widget"; }

                public class Report
                {
                    public string Describe(Widget widget) => $"a {widget} here";
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var toString = CompilationHarness.KeyOf(compilation, "App.Widget", "ToString");
        var describe = CompilationHarness.KeyOf(compilation, "App.Report", "Describe");

        Assert.Contains(describe, new ImpactSelector().Traverse(graph, [toString]).Impacted);
    }

    [Fact]
    public void An_interpolated_value_of_an_untracked_type_adds_nothing()
    {
        // The rule reaches through to a type's ToString, not to every member of every formatted
        // value: a BCL type is not in the graph and must not be put there.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Report
                {
                    public string Describe(int count) => $"{count} items";
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        Assert.All(graph.Nodes.Keys, key => Assert.StartsWith("TestAsm|", key, System.StringComparison.Ordinal));
    }

    /// <summary>
    /// A helper an initializer calls runs when the type is created, not where the initializer is
    /// written. The graph held the call against the field or property, which only a read of it
    /// depends on, so a test that merely constructs the type - or touches another static member of
    /// it - was not selected when the helper changed.
    /// </summary>
    [Theory]
    [InlineData("public int F = Seed.Make();", "new Holder()")]
    [InlineData("public int P { get; } = Seed.Make();", "new Holder()")]
    [InlineData("public Dep D { get; } = new(0);", "new Holder()")]
    [InlineData("public int F = Seed.Make(); public Holder() : this(1) { } public Holder(int x) { }", "new Holder()")]
    [InlineData("public static int S = Seed.Make(); public static int Other() => 1;", "Holder.Other()")]
    [InlineData("public static int S { get; } = Seed.Make(); public int Other = 1;", "new Holder()")]
    public void A_callee_of_an_initializer_reaches_whoever_runs_the_constructor(string member, string use)
    {
        var compilation = CompilationHarness.CompileValid($$"""
            namespace App
            {
                public class Dep { public Dep(int i) { } }
                public static class Seed { public static int Make() => 1; }
                public class Holder { {{member}} }
                public class Consumer { public object Create() => {{use}}; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var callee = member.Contains("new(0)", System.StringComparison.Ordinal)
            ? CompilationHarness.KeyOf(compilation, "App.Dep", ".ctor")
            : CompilationHarness.KeyOf(compilation, "App.Seed", "Make");
        var create = CompilationHarness.KeyOf(compilation, "App.Consumer", "Create");

        Assert.Contains(create, new ImpactSelector().Traverse(graph, [callee]).Impacted);
    }

    /// <summary>
    /// The initializer's helper reaches a derived type's creator too: the derived constructor calls
    /// the base's without saying so, the static constructor of a base runs when a derived instance is
    /// created, and so does an event's initializer.
    /// </summary>
    [Theory]
    [InlineData("public class Holder { public int F = Seed.Make(); public Holder() { } public Holder(int x) { } } public class Derived : Holder { }", "Seed", "Make", "new Derived()")]
    [InlineData("public class Holder { public int F = Seed.Make(); } public class Derived : Holder { public Derived(int x) { } public Derived() { } }", "Seed", "Make", "new Derived()")]
    [InlineData("public class Holder { public static int S = Seed.Make(); } public class Derived : Holder { }", "Seed", "Make", "new Derived()")]
    [InlineData("public class Holder { public event System.Func<int> E = Seed.Make; }", "Seed", "Make", "new Holder()")]
    [InlineData("public class Holder { public static event System.Func<int> E = Seed.Make; public static int Other() => 1; }", "Seed", "Make", "Holder.Other()")]
    public void An_initializer_reaches_the_creators_of_derived_types_and_of_events(string types, string type, string name, string use)
    {
        var compilation = CompilationHarness.CompileValid($$"""
            namespace App
            {
                public static class Seed { public static int Make() => 1; }
                {{types}}
                public class Elsewhere { public object Create() => new Holder(); }
                public class Consumer { public object Create() => {{use}}; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var seed = CompilationHarness.KeyOf(compilation, "App." + type, name);
        var create = CompilationHarness.KeyOf(compilation, "App.Consumer", "Create");

        Assert.Contains(create, new ImpactSelector().Traverse(graph, [seed]).Impacted);
    }

    [Fact]
    public void Reading_a_static_member_reaches_the_type_initializer()
    {
        // Nothing in the source calls the static constructor; reading Registry.Default runs it.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public static class Seed { public static int Make() => 1; }

                public static class Registry
                {
                    static Registry() { Default = Seed.Make(); }
                    public static int Default { get; }
                }

                public class Consumer { public int Read() => Registry.Default; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var make = CompilationHarness.KeyOf(compilation, "App.Seed", "Make");
        var read = CompilationHarness.KeyOf(compilation, "App.Consumer", "Read");

        Assert.Contains(read, new ImpactSelector().Traverse(graph, [make]).Impacted);
    }

    [Fact]
    public void Naming_a_type_does_not_reach_its_initializer()
    {
        // typeof(T) and a declaration do not run the static constructor, so they must not carry
        // its dependencies with them - that would make every mention of a type with statics as
        // expensive as using them.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public static class Seed { public static int Make() => 1; }

                public static class Registry
                {
                    static Registry() { Default = Seed.Make(); }
                    public static int Default { get; }
                }

                public class Consumer { public string Name() => typeof(Registry).Name; }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var make = CompilationHarness.KeyOf(compilation, "App.Seed", "Make");
        var name = CompilationHarness.KeyOf(compilation, "App.Consumer", "Name");

        Assert.DoesNotContain(name, new ImpactSelector().Traverse(graph, [make]).Impacted);
    }

    [Fact]
    public void A_using_statement_reaches_the_Dispose_it_will_call()
    {
        // Same family as the interpolation and static-initializer cases: the compiler emits the
        // call, the source never names it.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public sealed class Handle : System.IDisposable { public void Dispose() { } }

                public class Consumer
                {
                    public void Use() { using var handle = new Handle(); }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var dispose = CompilationHarness.KeyOf(compilation, "App.Handle", "Dispose");
        var use = CompilationHarness.KeyOf(compilation, "App.Consumer", "Use");

        Assert.Contains(use, new ImpactSelector().Traverse(graph, [dispose]).Impacted);
    }

    /// <summary>
    /// The calls the compiler makes behind an index or range, a pin, a condition and a tuple
    /// comparison, which no source line names (TR3). Editing the hidden member used to select
    /// nothing.
    /// </summary>
    [Theory]
    [InlineData("Length", "public int Use(Ring r) => r[^1];")]
    [InlineData("Slice", "public int[] Use(Ring r) => r[1..3];")]
    [InlineData("op_False", "public Flag Use(Flag a, Flag b) => a && b;")]
    // The user type is the right operand only; the left one is converted to it.
    [InlineData("op_False", "public Flag Use(bool t, Flag b) => t && b;")]
    [InlineData("op_True", "public int Use(Flag a) { try { return 1; } catch (System.Exception) when (a) { return 2; } }")]
    // A tuple literal with a null element has no type of its own.
    [InlineData("op_Equality", "public bool Use(Flag a, Flag b) => (a, null) == (b, null);")]
    [InlineData("op_Inequality", "public bool Use(Flag a, Flag b) { (Flag, int)? x = (a, 1); (Flag, int)? y = (b, 1); return x != y; }")]
    [InlineData("Length", "public int Use(Ring r) => r?[^1] ?? 0;")]
    [InlineData("Length", "public bool Use(Ring r) => r is [.., 0];")]
    [InlineData("Length", "public Ring Use() => new Ring { [^1] = 1 };")]
    [InlineData("op_True", "public int Use(Flag a) { if (a) { return 1; } return 0; }")]
    [InlineData("op_Equality", "public bool Use(Flag a, Flag b) => (a, 1) == (b, 1);")]
    [InlineData("GetPinnableReference", "public unsafe int Use(Ring r) { fixed (int* p = r) { return *p; } }")]
    public void A_call_the_compiler_makes_for_an_operator_is_reached(string hidden, string consumer)
    {
        var compilation = CompilationHarness.CompileValid($$"""
            namespace App
            {
                public class Ring
                {
                    public int Length => 4;
                    public int this[int i] { get => i; set { } }
                    public int[] Slice(int start, int length) => new int[length];
                    public ref readonly int GetPinnableReference() => ref data[0];
                    private readonly int[] data = new int[4];
                }

                public class Flag
                {
                    public static implicit operator Flag(bool b) => new Flag();
                    public static bool operator true(Flag f) => true;
                    public static bool operator false(Flag f) => false;
                    public static Flag operator &(Flag a, Flag b) => a;
                    public static Flag operator |(Flag a, Flag b) => a;
                    public static bool operator ==(Flag a, Flag b) => true;
                    public static bool operator !=(Flag a, Flag b) => false;
                    public override bool Equals(object? o) => true;
                    public override int GetHashCode() => 0;
                }

                public class Consumer
                {
                    {{consumer}}
                }
            }
            """, allowUnsafe: true);

        var graph = CompilationHarness.BuildGraph(compilation);

        var owner = hidden is "Length" or "Slice" or "GetPinnableReference" ? "App.Ring" : "App.Flag";
        var member = CompilationHarness.KeyOf(compilation, owner, hidden);
        var use = CompilationHarness.KeyOf(compilation, "App.Consumer", "Use");

        Assert.Contains(use, new ImpactSelector().Traverse(graph, [member]).Impacted);
    }

    /// <summary>
    /// A user-defined implicit conversion is a call nothing names, in every place a value can
    /// meet the type it converts to (#42). Each of these used to record no edge, so a change to the
    /// operator's body selected nothing.
    /// </summary>
    [Theory]
    [InlineData("argument", "public decimal Use() => Take(5m);")]
    [InlineData("return", "public Money Use() { return 5m; }")]
    [InlineData("arrow", "public Money Use() => 5m;")]
    [InlineData("initializer", "public Money Use() { Money m = 5m; return m; }")]
    [InlineData("assignment", "public Money Use() { Money m; m = 5m; return m; }")]
    [InlineData("lambda", "public System.Func<Money> Use() => () => 5m;")]
    [InlineData("collection", "public Money[] Use() => new Money[] { 5m };")]
    [InlineData("foreach", "public decimal Use() { decimal t = 0; foreach (Money m in new[] { 1m }) t += m.Amount; return t; }")]
    public void An_implicit_conversion_reaches_the_code_that_converts(string context, string use)
    {
        var compilation = CompilationHarness.CompileValid($$"""
            namespace App
            {
                public readonly struct Money
                {
                    public Money(decimal amount) { Amount = amount; }
                    public decimal Amount { get; }
                    public static implicit operator Money(decimal amount) => new Money(amount);
                }

                public class Consumer
                {
                    public decimal Take(Money money) => money.Amount;
                    {{use}}
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var conversion = CompilationHarness.KeyOf(compilation, "App.Money", "op_Implicit");
        var user = CompilationHarness.KeyOf(compilation, "App.Consumer", "Use");

        Assert.True(new ImpactSelector().Traverse(graph, [conversion]).Impacted.Contains(user), context);
    }

    /// <summary>
    /// <c>foreach (var (x, y) in points)</c> calls <c>Deconstruct</c> per element without naming
    /// it, and the deconstructing form of the loop used to record nothing at all (#42).
    /// </summary>
    [Fact]
    public void A_deconstructing_foreach_reaches_the_Deconstruct_it_will_call()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Point
                {
                    public void Deconstruct(out int x, out int y) { x = 1; y = 2; }
                }

                public class Consumer
                {
                    public int Sum(Point[] points)
                    {
                        var total = 0;
                        foreach (var (x, y) in points) { total += x + y; }
                        return total;
                    }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var deconstruct = CompilationHarness.KeyOf(compilation, "App.Point", "Deconstruct");
        var sum = CompilationHarness.KeyOf(compilation, "App.Consumer", "Sum");

        Assert.Contains(sum, new ImpactSelector().Traverse(graph, [deconstruct]).Impacted);
    }

    [Fact]
    public void A_deconstruction_reaches_the_Deconstruct_it_will_call()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Point
                {
                    public void Deconstruct(out int x, out int y) { x = 1; y = 2; }
                }

                public class Consumer
                {
                    public int Sum(Point point) { var (x, y) = point; return x + y; }
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var deconstruct = CompilationHarness.KeyOf(compilation, "App.Point", "Deconstruct");
        var sum = CompilationHarness.KeyOf(compilation, "App.Consumer", "Sum");

        Assert.Contains(sum, new ImpactSelector().Traverse(graph, [deconstruct]).Impacted);
    }

    [Fact]
    public void A_collection_initializer_reaches_the_Add_it_will_call()
    {
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Bag : System.Collections.IEnumerable
                {
                    public void Add(int value) { }
                    public System.Collections.IEnumerator GetEnumerator() => null!;
                }

                public class Consumer
                {
                    public Bag Make() => new Bag { 1, 2 };
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var add = CompilationHarness.KeyOf(compilation, "App.Bag", "Add");
        var make = CompilationHarness.KeyOf(compilation, "App.Consumer", "Make");

        Assert.Contains(make, new ImpactSelector().Traverse(graph, [add]).Impacted);
    }

    [Fact]
    public void A_handler_nothing_names_is_reached_through_its_request_type()
    {
        // Mediator dispatch: the caller names the request and the mediator, never the handler,
        // and a container resolves it by scanning. Confirmed missing on a real application before
        // this edge existed - changing the handler selected nothing at all.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public interface IHandler<TRequest, TResponse> { TResponse Handle(TRequest request); }

                public class ListQuery { }

                public class ListHandler : IHandler<ListQuery, int>
                {
                    public int Handle(ListQuery request) => 1;
                }

                public class Endpoint
                {
                    public object Run() => new ListQuery();
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var handle = CompilationHarness.KeyOf(compilation, "App.ListHandler", "Handle");
        var run = CompilationHarness.KeyOf(compilation, "App.Endpoint", "Run");

        Assert.Contains(run, new ImpactSelector().Traverse(graph, [handle]).Impacted);
    }

    [Fact]
    public void A_handler_something_constructs_is_not_reached_through_its_request_type()
    {
        // The guard that keeps this affordable. Once anything names the concrete type it has
        // ordinary edges, and following the request type as well would connect every
        // AbstractValidator<Person> to everything that touches a Person.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public interface IHandler<TRequest, TResponse> { TResponse Handle(TRequest request); }

                public class ListQuery { }

                public class ListHandler : IHandler<ListQuery, int>
                {
                    public int Handle(ListQuery request) => 1;
                }

                public class Registrar { public object Make() => new ListHandler(); }

                public class Unrelated
                {
                    public object Run() => new ListQuery();
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var handle = CompilationHarness.KeyOf(compilation, "App.ListHandler", "Handle");
        var run = CompilationHarness.KeyOf(compilation, "App.Unrelated", "Run");

        Assert.DoesNotContain(run, new ImpactSelector().Traverse(graph, [handle]).Impacted);
    }

    [Fact]
    public void A_type_argument_that_is_not_a_parameter_is_not_a_request()
    {
        // "Selected by a T" is not the same as "has some T in it". IEnumerable<Widget> must not
        // connect a collection's members to everything that touches a Widget.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public class Widget { }

                public class Widgets : System.Collections.Generic.IEnumerable<Widget>
                {
                    public System.Collections.Generic.IEnumerator<Widget> GetEnumerator() => null!;
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!;
                }

                public class Unrelated { public object Run() => new Widget(); }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var getEnumerator = CompilationHarness.KeyOf(compilation, "App.Widgets", "GetEnumerator");
        var run = CompilationHarness.KeyOf(compilation, "App.Unrelated", "Run");

        Assert.DoesNotContain(run, new ImpactSelector().Traverse(graph, [getEnumerator]).Impacted);
    }

    [Fact]
    public void An_override_of_a_BCL_member_is_reached_where_its_type_is_handed_over()
    {
        // The shape NodaTime's PeriodTest.Comparer_DurationablePeriods has. The test calls
        // IComparer<Period>.Compare on what CreateComparer returns; that lands in
        // PeriodComparer.Compare, which calls ToDuration. Both the interface and the overridden
        // Comparer<T>.Compare are BCL members with no node, so breaking ToDuration had no path to
        // the test.
        var compilation = CompilationHarness.CompileValid("""
            using System.Collections.Generic;

            namespace App
            {
                public sealed class Period
                {
                    public int Months;
                    public long ToDuration() => Months;

                    public static IComparer<Period> CreateComparer() => new PeriodComparer();

                    private sealed class PeriodComparer : Comparer<Period>
                    {
                        public override int Compare(Period x, Period y) => x.ToDuration().CompareTo(y.ToDuration());
                    }
                }

                public class PeriodTests
                {
                    public int Compares() => Period.CreateComparer().Compare(new Period(), new Period());
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var toDuration = CompilationHarness.KeyOf(compilation, "App.Period", "ToDuration");
        var test = CompilationHarness.KeyOf(compilation, "App.PeriodTests", "Compares");

        Assert.Contains(test, new ImpactSelector().Traverse(graph, [toDuration]).Impacted);
    }

    [Fact]
    public void An_implementation_in_a_base_class_is_reached_where_a_subclass_is_handed_over()
    {
        // The BCL sorts a List<Sorted>, and Sorted's comparison is the one Ranked declares. The
        // site names only the subclass, so the hubs of a type and its bases are linked.
        var compilation = CompilationHarness.CompileValid("""
            using System;
            using System.Collections.Generic;

            namespace App
            {
                public abstract class Ranked : IComparable<Ranked>
                {
                    public int Rank;
                    public int CompareTo(Ranked other) => Rank.CompareTo(other.Rank);
                }

                public sealed class Sorted : Ranked { }

                public static class Sorter
                {
                    public static void Sort(List<Sorted> items) => items.Sort();
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var compareTo = CompilationHarness.KeyOf(compilation, "App.Ranked", "CompareTo");
        var sort = CompilationHarness.KeyOf(compilation, "App.Sorter", "Sort");

        Assert.Contains(sort, new ImpactSelector().Traverse(graph, [compareTo]).Impacted);
    }

    [Fact]
    public void An_external_generic_over_a_type_is_where_its_Equals_is_called()
    {
        // xUnit's Assert.Equal<T> converts nothing and calls T's Equals from inside xUnit, through
        // EqualityComparer<T>.Default - the same shape as this.
        var compilation = CompilationHarness.CompileValid("""
            using System.Collections.Generic;

            namespace App
            {
                public sealed class Money
                {
                    public int Cents;
                    public override bool Equals(object other) => other is Money m && m.Cents == Cents;
                    public override int GetHashCode() => Cents;
                }

                public static class Check
                {
                    public static bool Same(Money a, Money b) => EqualityComparer<Money>.Default.Equals(a, b);
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var equals = CompilationHarness.KeyOf(compilation, "App.Money", "Equals");
        var same = CompilationHarness.KeyOf(compilation, "App.Check", "Same");

        Assert.Contains(same, new ImpactSelector().Traverse(graph, [equals]).Impacted);
    }

    [Fact]
    public void Only_the_places_that_hand_an_instance_over_are_reached()
    {
        // The edge is for members the BCL can call, and only where the BCL can get hold of an
        // instance. Make creates a Widget and keeps it in the solution; Box hands one over as
        // object. And a member nothing outside can dispatch to stays reachable only by its callers.
        var compilation = CompilationHarness.CompileValid("""
            namespace App
            {
                public sealed class Widget
                {
                    public int Size() => 3;
                    public override string ToString() => "widget";
                }

                public static class Factory
                {
                    public static Widget Make() => new Widget();
                    public static object Box() => new Widget();
                }
            }
            """);

        var graph = CompilationHarness.BuildGraph(compilation);

        var make = CompilationHarness.KeyOf(compilation, "App.Factory", "Make");
        var box = CompilationHarness.KeyOf(compilation, "App.Factory", "Box");
        var fromToString = new ImpactSelector().Traverse(graph, [CompilationHarness.KeyOf(compilation, "App.Widget", "ToString")]).Impacted;
        var fromSize = new ImpactSelector().Traverse(graph, [CompilationHarness.KeyOf(compilation, "App.Widget", "Size")]).Impacted;

        Assert.Contains(box, fromToString);
        Assert.DoesNotContain(make, fromToString);
        Assert.DoesNotContain(box, fromSize);
    }
}
