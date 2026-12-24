namespace Tia.Integration.Tests;

/// <summary>
/// End-to-end selection over the fixture solution: real git, real MSBuild, real filters. These
/// assert the exact expected test set, which is the only way to catch over-selection - a tool that
/// quietly selects everything passes every "no misses" check there is.
/// </summary>
[Collection(nameof(FixtureCollection))]
public sealed class SelectionTests(XunitFixtureRepository repository) : IDisposable
{
    private const int TotalTests = 12;

    private const int XunitTests = 9;

    /// <summary>
    /// Runs on every selection that has anything to select. <c>ReflectiveFactory</c> resolves a
    /// type by name, so a change anywhere could alter what it constructs and no static edge would
    /// show it - the only sound reading is that its test is always impacted. Spelling it into each
    /// expectation, rather than hiding it in a helper, keeps the cost of that decision visible.
    /// </summary>
    private const string AlwaysReflective = "Fixtures.Tests.ReflectiveFactoryTests.Describes_a_type_it_only_knows_by_name";

    public void Dispose() => repository.Revert();

    [Fact]
    public async Task An_ordinary_method_change_selects_only_its_own_test()
    {
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");

        var report = await repository.AnalyzeAsync();

        Assert.Equal("selective", report.Mode);
        Assert.Equal(["Fixtures.Tests.CalculatorTests.Adds", AlwaysReflective], FixtureRepository.SelectedTests(report));
        Assert.Empty(report.UntestedChanges);
    }

    [Fact]
    public async Task A_real_report_validates_against_the_published_schema()
    {
        // The schema tests in Tia.Core.Tests build their reports by hand. This one is what the
        // analysis writes, nulls and defaults included, checked against the file a consumer
        // downloads (#94).
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");

        var report = await repository.AnalyzeAsync(reportSkipped: true, maxFilterLength: 10);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "tia.slnx")))
        {
            root = root.Parent ?? throw new InvalidOperationException("tia.slnx not found above the test assembly.");
        }

        var published = await File.ReadAllTextAsync(Path.Combine(root.FullName, "docs", "report.schema.json"), TestContext.Current.CancellationToken);
        var result = Json.Schema.JsonSchema.FromText(published)
            .Evaluate(System.Text.Json.JsonDocument.Parse(report.ToJson()).RootElement, new Json.Schema.EvaluationOptions { OutputFormat = Json.Schema.OutputFormat.List });

        Assert.True(result.IsValid, string.Join("; ", (result.Details ?? [])
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation} {e.Key}: {e.Value}"))));
        Assert.Contains(report.Projects, p => p.FilterInFile);
        Assert.NotNull(report.SkippedTests);
    }

    [Fact]
    public async Task Report_skipped_lists_exactly_the_tests_that_will_not_run()
    {
        // #75: a later failure of one of these is a selection miss, so the list has to be the
        // complement of what runs - in every project, including one nothing was selected from.
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");

        var report = await repository.AnalyzeAsync(reportSkipped: true);

        Assert.NotNull(report.SkippedTests);
        var xunit = Assert.Single(report.SkippedTests, s => s.Project == "Fixtures.Tests");
        Assert.Equal(XunitTests - 2, xunit.Tests.Count);
        Assert.DoesNotContain("Fixtures.Tests.CalculatorTests.Adds", xunit.Tests);
        Assert.DoesNotContain(AlwaysReflective, xunit.Tests);
        Assert.Contains("Fixtures.Tests.CalculatorTests.Subtracts", xunit.Tests);

        var nunit = Assert.Single(report.SkippedTests, s => s.Project == "Fixtures.NUnitTests");
        Assert.Equal(TotalTests - XunitTests, nunit.Tests.Count);
    }

    [Fact]
    public async Task Skipped_tests_are_left_out_unless_asked_for()
    {
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");

        var report = await repository.AnalyzeAsync();

        Assert.Null(report.SkippedTests);
        Assert.DoesNotContain("skippedTests", report.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_method_no_test_calls_is_reported_as_untested()
    {
        // #70. Advisory: it changes nothing about what runs, only what the report says.
        repository.Edit("Fixtures.Core/Calculator.cs",
            "public int Subtract(int a, int b) => a - b;",
            "public int Subtract(int a, int b) => a - b;\n\n    public int Multiply(int a, int b) => a * b;");

        var report = await repository.AnalyzeAsync();

        var untested = Assert.Single(report.UntestedChanges);
        Assert.Contains("Calculator.Multiply", untested.Symbol, StringComparison.Ordinal);
        Assert.Equal("Fixtures.Core/Calculator.cs", untested.File);
        Assert.Equal(10, untested.Line);
        Assert.Equal(0, report.UncheckedChanges);
    }

    [Fact]
    public async Task Interface_dispatch_connects_an_implementation_to_the_code_that_only_sees_the_interface()
    {
        repository.Edit("Fixtures.Core/Greeting.cs", """$"Hello, {name}";""", """$"Hi, {name}";""");

        var report = await repository.AnalyzeAsync();

        // GreeterService only ever names IGreeter, so the interface edge is the only path.
        // GermanGreeterTests names the sibling implementation directly, and nothing about a change
        // to EnglishGreeter says anything about it - going up to the interface and straight back
        // down would claim otherwise.
        Assert.Equal(
            ["Fixtures.Tests.GreeterServiceTests.Welcomes_through_the_interface", AlwaysReflective],
            FixtureRepository.SelectedTests(report));
    }

    [Fact]
    public async Task Changing_an_implementation_no_test_can_reach_selects_only_its_own_test()
    {
        // GreeterServiceTests injects an EnglishGreeter. It calls IGreeter.Greet, so it reaches
        // the interface member - but nothing in it can ever get hold of a GermanGreeter, so it
        // cannot dispatch to one. Reaching the interface is not enough on its own.
        repository.Edit("Fixtures.Core/Greeting.cs", """$"Hallo, {name}";""", """$"Servus, {name}";""");

        var report = await repository.AnalyzeAsync();

        Assert.Equal(
            ["Fixtures.Tests.GermanGreeterTests.Greets_in_german", AlwaysReflective],
            FixtureRepository.SelectedTests(report));
    }

    [Fact]
    public async Task One_half_of_a_partial_class_selects_only_the_test_for_that_half()
    {
        repository.Edit("Fixtures.Core/Splitter.Part2.cs", "return parts[^1];", "return parts[parts.Length - 1];");

        var report = await repository.AnalyzeAsync();

        Assert.Equal([AlwaysReflective, "Fixtures.Tests.SplitterTests.Takes_the_last"], FixtureRepository.SelectedTests(report));
    }

    [Fact]
    public async Task An_open_generic_is_reached_through_its_constructed_form()
    {
        repository.Edit("Fixtures.Core/Box.cs", "public void Put(T value) => _value = value;", "public void Put(T value) { _value = value; }");

        var report = await repository.AnalyzeAsync();

        Assert.Equal(["Fixtures.Tests.BoxTests.Round_trips", AlwaysReflective], FixtureRepository.SelectedTests(report));
    }

    [Fact]
    public async Task Changing_a_constant_widens_to_the_whole_project_and_says_so()
    {
        repository.Edit("Fixtures.Core/Limits.cs", "public const int MaxRetries = 3;", "public const int MaxRetries = 4;");

        var report = await repository.AnalyzeAsync();

        Assert.Contains(report.Widenings, w => w.Cause == "ConstantInlining");
        Assert.Equal(TotalTests, report.SelectedTests);
    }

    [Fact]
    public async Task A_type_reachable_only_by_reflection_still_selects_the_test_that_runs_it()
    {
        // Nothing statically references Widget - the factory names it as a string - and Widget
        // lives in its own file, so this is not the easy version of the case: the changed file
        // holds no reflection at all, and nothing the traversal reaches does either. The test is
        // selected only because every reflecting member in the solution is seeded, whether or not
        // anything reaches it. Scanning reached files alone missed exactly this on NodaTime.
        repository.Edit("Fixtures.Core/Widget.cs", """public override string ToString() => "widget";""",
            """public override string ToString() => "a widget";""");

        var report = await repository.AnalyzeAsync();

        Assert.Contains(report.Widenings, w => w.Cause == "Reflection");
        Assert.Contains(AlwaysReflective, FixtureRepository.SelectedTests(report));
    }

    [Fact]
    public async Task Reflection_is_reported_but_does_not_drag_in_unrelated_tests()
    {
        repository.Edit("Fixtures.Core/ReflectiveFactory.cs",
            "var instance = type is null ? null : Activator.CreateInstance(type);",
            "object? instance = type is null ? null : Activator.CreateInstance(type);");

        var report = await repository.AnalyzeAsync();

        Assert.Contains(report.Widenings, w => w.Cause == "Reflection");
        Assert.Equal([AlwaysReflective], FixtureRepository.SelectedTests(report));
    }

    [Fact]
    public async Task A_project_file_change_bails_out_to_a_full_run()
    {
        repository.Edit("Fixtures.Core/Fixtures.Core.csproj", "<RootNamespace>Fixtures.Core</RootNamespace>",
            "<RootNamespace>Fixtures.Core</RootNamespace>\n    <NoWarn>CS0168</NoWarn>");

        var report = await repository.AnalyzeAsync();

        Assert.Equal("full", report.Mode);
        Assert.Contains(report.FullRunReasons, r => r.Contains("Fixtures.Core.csproj", StringComparison.Ordinal));
        Assert.Equal(TotalTests, report.SelectedTests);
    }

    [Fact]
    public async Task A_test_data_file_widens_its_project()
    {
        repository.Write("Fixtures.Tests/testdata.json", """{ "cases": [1, 2, 3] }""");

        var report = await repository.AnalyzeAsync();

        // The file belongs to the xUnit project, so only that project widens - nothing depends
        // on a test project.
        Assert.Contains(report.Widenings, w => w.Cause == "ContentFile");
        Assert.Equal(XunitTests, report.SelectedTests);
    }

    [Fact]
    public async Task An_assembly_attribute_widens_its_project_and_the_projects_that_depend_on_it()
    {
        // A file holding nothing but an assembly attribute has no declaration for the change to
        // land on. It used to be reported as an Unmapped widening and then select nothing (#35).
        repository.Write("Fixtures.Core/AssemblyInfo.cs", """[assembly: System.Reflection.AssemblyMetadata("issue", "35")]""");

        var report = await repository.AnalyzeAsync();

        Assert.Equal("selective", report.Mode);
        Assert.Contains(report.Widenings, w => w is { Cause: "Unmapped", Scope: "Fixtures.Core" });
        Assert.Contains(report.Widenings, w => w is { Cause: "Dependent", Scope: "Fixtures.NUnitTests" });
        Assert.Equal(TotalTests, report.SelectedTests);
    }

    [Fact]
    public async Task A_top_level_statement_widens_its_project()
    {
        // The xUnit project is an executable, so it can hold top-level statements. They compile
        // into an entry point no declaration names, and the project is the narrowest scope that
        // holds them. Nothing depends on a test project, so the NUnit tests stay out.
        repository.Write("Fixtures.Tests/Startup.cs", """System.Console.WriteLine("tia");""");

        var report = await repository.AnalyzeAsync();

        // Selective, so the file compiled: a compile error would run everything and say nothing
        // about how the statement was read.
        Assert.Equal("selective", report.Mode);
        Assert.Contains(report.Widenings, w => w is { Cause: "Unmapped", Scope: "Fixtures.Tests" });
        Assert.Equal(XunitTests, report.SelectedTests);
    }

    [Fact]
    public async Task A_using_added_beside_the_types_of_a_file_marks_them_and_widens_nothing()
    {
        // The other side of #35. A using directive lies outside every declaration too, but in an
        // ordinary file it rebinds that file's types and nothing else.
        repository.Edit("Fixtures.Core/Calculator.cs", "namespace Fixtures.Core;", "using System.Text;\n\nnamespace Fixtures.Core;");

        var report = await repository.AnalyzeAsync();

        Assert.DoesNotContain(report.Widenings, w => w.Cause == "Unmapped");
        Assert.Equal(
            ["Fixtures.Tests.CalculatorTests.Adds", "Fixtures.Tests.CalculatorTests.Subtracts", AlwaysReflective],
            FixtureRepository.SelectedTests(report));
    }

    [Fact]
    public async Task An_untouched_diff_selects_nothing()
    {
        var report = await repository.AnalyzeAsync();

        Assert.Equal("selective", report.Mode);
        Assert.Equal(0, report.SelectedTests);
        Assert.Equal(TotalTests, report.TotalTests);
    }

    [Fact]
    public async Task The_emitted_filter_is_the_dialect_the_runner_needs()
    {
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");

        var report = await repository.AnalyzeAsync();

        var project = report.Projects.Single(p => p.Name == "Fixtures.Tests");
        Assert.Equal("XUnitV3", project.Framework);
        Assert.Equal("MicrosoftTestingPlatform", project.Runner);
        Assert.True(project.Filtered);
        Assert.Equal(
            ["--filter-method", "Fixtures.Tests.CalculatorTests.Adds", "--filter-method", AlwaysReflective],
            project.FilterArguments);
    }

    [Fact]
    public async Task An_NUnit_project_on_the_VSTest_bridge_gets_VSTest_syntax()
    {
        repository.Edit("Fixtures.Core/Counter.cs", "public int Decrement() => --_value;", "public int Decrement() { return --_value; }");

        var report = await repository.AnalyzeAsync();

        var project = report.Projects.Single(p => p.Name == "Fixtures.NUnitTests");
        Assert.Equal("NUnit", project.Framework);
        Assert.Equal("VsTest", project.Runner);
        Assert.True(project.Filtered);
        Assert.Equal(["--filter", "FullyQualifiedName~Fixtures.NUnitTests.CounterTests.Decrements"], project.FilterArguments);
    }

    [Fact]
    public async Task The_NUnit_filter_runs_exactly_the_selected_tests()
    {
        // Asserting the argument list is not the same as asserting the runner agrees with it. The
        // xUnit dialect once emitted a perfectly reasonable-looking filter that selected nothing,
        // and only executing it found that out - so every dialect earns an execution test, not
        // just the one that was caught.
        repository.Edit("Fixtures.Core/Counter.cs", "public int Decrement() => --_value;", "public int Decrement() => _value -= 1;");

        var report = await repository.AnalyzeAsync();
        var project = report.Projects.Single(p => p.Name == "Fixtures.NUnitTests");

        Assert.Equal("NUnit", project.Framework);
        Assert.NotEmpty(project.Tests);
        Assert.Equal(project.Tests, repository.RunAndCollectExecuted(report, project.Name));
    }

    [Fact]
    public async Task A_selection_whose_filter_matches_no_test_fails_the_run_instead_of_passing_it()
    {
        // VSTest exits 0 when a filter matches nothing. A test name that is wrong in any way - a
        // parameterised fixture reported under a different name than tia emits - used to read as
        // a green run that had run nothing.
        repository.Edit("Fixtures.Core/Counter.cs", "public int Decrement() => --_value;", "public int Decrement() => _value -= 1;");

        var report = await repository.AnalyzeAsync();
        var project = report.Projects.Single(p => p.Name == "Fixtures.NUnitTests");
        var mode = Tia.Frameworks.TestCommandBuilder.ModeOf(report);

        int Exit(IReadOnlyList<string> filter) => Tia.Core.Infrastructure.ProcessRunner.Run(
            "dotnet",
            Tia.Frameworks.TestCommandBuilder.Build(project, mode, [], filter, requireTests: true),
            repository.Root).ExitCode;

        Assert.Equal(0, Exit(project.FilterArguments));
        Assert.NotEqual(0, Exit(["--filter", "FullyQualifiedName~Fixtures.NUnitTests.NoSuchFixture.NoSuchTest"]));
    }

    [Fact]
    public async Task A_parameterised_or_generic_NUnit_fixture_is_run_by_the_filter_tia_emits()
    {
        // NUnit reports Cls(1).Method and Gen<Int32>.Method for these. The filter used to name
        // them by their declared name, matched nothing, and the run came back green.
        repository.Write("Fixtures.NUnitTests/FixtureShapes.cs", """
            using Fixtures.Core;
            using NUnit.Framework;

            namespace Fixtures.NUnitTests;

            [TestFixture(1)]
            [TestFixture(2)]
            public class ArgumentFixtureTests(int start)
            {
                [Test]
                public void Decrements() => Assert.That(new Counter().Decrement(), Is.EqualTo(-1));
            }

            [TestFixture(typeof(int))]
            [TestFixture(typeof(string))]
            public class GenericFixtureTests<T>
            {
                [Test]
                public void Decrements() => Assert.That(new Counter().Decrement(), Is.EqualTo(-1));
            }
            """);
        repository.Edit("Fixtures.Core/Counter.cs", "public int Decrement() => --_value;", "public int Decrement() => _value -= 1;");

        // Three of the five tests are selected, which is exactly the share above which a project
        // runs whole; the filter is what is being tested, so it is asked to filter regardless.
        var report = await repository.AnalyzeAsync(coverageThreshold: 0.95);
        var project = report.Projects.Single(p => p.Name == "Fixtures.NUnitTests");
        Assert.True(project.Filtered, $"the selection has to be filtered for the filter to be what is tested: {project.UnfilteredReason} ({project.SelectedTests} of {project.TotalTests})");

        var executed = repository.RunAndCollectExecuted(report, project.Name);

        Assert.Equal(
            [.. project.Tests.Select(Tia.Core.Validation.TrxParser.NormalizeTestName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            executed);
        Assert.Contains("Fixtures.NUnitTests.ArgumentFixtureTests.Decrements", executed);
        Assert.Contains("Fixtures.NUnitTests.GenericFixtureTests`1.Decrements", executed);
    }

    [Fact]
    public async Task An_NUnit_SetUp_method_reaches_every_test_in_its_class()
    {
        // Nothing calls CreateCounter; only the fixture edge connects it to the tests it serves.
        repository.Edit("Fixtures.NUnitTests/CounterTests.cs", "_counter = new Counter();", "_counter = new Counter() { };");

        var report = await repository.AnalyzeAsync();

        Assert.Equal(
            [
                "Fixtures.NUnitTests.CounterTests.Decrements",
                "Fixtures.NUnitTests.CounterTests.Increments",
                "Fixtures.NUnitTests.CounterTests.Increments_repeatedly",
                AlwaysReflective,
            ],
            FixtureRepository.SelectedTests(report).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_parameterised_test_is_selected_whole()
    {
        repository.Edit("Fixtures.Core/Counter.cs", "public int Increment() => ++_value;", "public int Increment() { return ++_value; }");

        var report = await repository.AnalyzeAsync();

        // Two [TestCase]s, one entry: sub-case selection is not expressible in any dialect.
        Assert.Contains("Fixtures.NUnitTests.CounterTests.Increments_repeatedly", FixtureRepository.SelectedTests(report));
        Assert.Single(FixtureRepository.SelectedTests(report), t => t.EndsWith("Increments_repeatedly", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_emitted_filter_runs_exactly_the_selected_tests()
    {
        // Selects one whole class and part of another, which is the shape that tempts a dialect
        // into mixing filter kinds. Running it is the only way to find out whether it worked.
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Subtract(int a, int b) => a - b;", "public int Subtract(int a, int b) => a + -b;");
        repository.Edit("Fixtures.Core/Splitter.Part2.cs", "return parts[^1];", "return parts[parts.Length - 1];");

        var report = await repository.AnalyzeAsync();
        var selected = FixtureRepository.SelectedTests(report);

        Assert.Equal(
            [
                "Fixtures.Tests.CalculatorTests.Adds",
                "Fixtures.Tests.CalculatorTests.Subtracts",
                AlwaysReflective,
                "Fixtures.Tests.SplitterTests.Takes_the_last",
            ],
            selected);

        Assert.Equal(selected, repository.RunAndCollectExecuted(report, "Fixtures.Tests"));
    }

    [Fact]
    public async Task A_filter_too_long_for_the_command_line_goes_in_a_file_and_runs_exactly_the_selection()
    {
        // A limit no filter fits under stands in for a real 30,000-character one, which these
        // fixtures are too small to produce. What it proves is the path: the filter goes in a
        // response file the test application reads, and still selects exactly these tests (#90).
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");
        repository.Edit("Fixtures.Core/Splitter.Part2.cs", "return parts[^1];", "return parts[parts.Length - 1];");

        var report = await repository.AnalyzeAsync(maxFilterLength: 10);
        var project = report.Projects.Single(p => p.Name == "Fixtures.Tests");

        Assert.True(project.Filtered);
        Assert.True(project.FilterInFile);
        Assert.DoesNotContain(report.Widenings, w => w.Scope == project.Name && w.Cause == "Unfiltered");
        Assert.Equal(project.Tests.Order(StringComparer.Ordinal), repository.RunAndCollectExecuted(report, project.Name));
    }

    [Fact]
    public async Task A_VSTest_filter_too_long_for_the_command_line_goes_in_run_settings_and_runs_exactly_the_selection()
    {
        repository.Edit("Fixtures.Core/Counter.cs", "public int Decrement() => --_value;", "public int Decrement() => _value -= 1;");

        var report = await repository.AnalyzeAsync(maxFilterLength: 10);
        var project = report.Projects.Single(p => p.Name == "Fixtures.NUnitTests");

        Assert.True(project.Filtered);
        Assert.True(project.FilterInFile);
        Assert.False(project.HasRunSettings);
        Assert.Equal(project.Tests, repository.RunAndCollectExecuted(report, project.Name));
    }

    [Fact]
    public async Task A_fully_selected_class_collapses_and_still_runs_exactly_those_tests()
    {
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");
        repository.Edit("Fixtures.Core/Calculator.cs", "public int Subtract(int a, int b) => a - b;", "public int Subtract(int a, int b) => a + -b;");

        var report = await repository.AnalyzeAsync();

        // The reflective test is always in the selection, and it is its class's only test. That
        // class used to stay a method filter, which - since xUnit v3 cannot mix the two kinds -
        // turned CalculatorTests back into methods as well. Both are classes now (#88), and the
        // runner is what says the two class filters run exactly these three tests.
        var project = report.Projects.Single(p => p.Name == "Fixtures.Tests");
        Assert.All(project.FilterArguments.Where((_, i) => i % 2 == 0), a => Assert.Equal("--filter-class", a));
        Assert.Equal(
            ["Fixtures.Tests.CalculatorTests", "Fixtures.Tests.ReflectiveFactoryTests"],
            project.FilterArguments.Where((_, i) => i % 2 == 1).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["Fixtures.Tests.CalculatorTests.Adds", "Fixtures.Tests.CalculatorTests.Subtracts", AlwaysReflective],
            repository.RunAndCollectExecuted(report, "Fixtures.Tests"));
        Assert.True(project.Filtered);
    }

    [Fact]
    public async Task The_second_run_reuses_the_cached_graph()
    {
        await repository.AnalyzeAsync(useCache: true);

        // The assertion this test was missing. It only ever checked that something was *rebuilt*,
        // which is true with the cache switched off entirely - so the test that exists to prove
        // the cache works would have passed if it did not.
        var warm = await repository.AnalyzeAsync(useCache: true);
        Assert.True(warm.Graph.ProjectsReused > 0, "nothing was reused from the cache");
        Assert.Equal(0, warm.Graph.ProjectsRebuilt);
        Assert.True(warm.Graph.FromCache);

        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");
        var second = await repository.AnalyzeAsync(useCache: true);

        // Fixtures.Core changed, so it and its dependent Fixtures.Tests are rebuilt; a solution
        // with untouched projects would reuse those.
        Assert.True(second.Graph.ProjectsRebuilt > 0);
        Assert.Equal(["Fixtures.Tests.CalculatorTests.Adds", AlwaysReflective], FixtureRepository.SelectedTests(second));
    }

    [Fact]
    public async Task A_comment_only_change_selects_nothing()
    {
        repository.Edit(
            "Fixtures.Core/Calculator.cs",
            "public int Add(int a, int b) => a + b;",
            "// addition, in case that was unclear\n    public int Add(int a, int b) => a + b;");

        var report = await repository.AnalyzeAsync();

        Assert.Empty(FixtureRepository.SelectedTests(report));
        Assert.Contains(report.Diagnostics, d => d.Contains("only comments or formatting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_comment_next_to_a_real_change_does_not_hide_it()
    {
        repository.Edit(
            "Fixtures.Core/Calculator.cs",
            "public int Add(int a, int b) => a + b;",
            "// addition\n    public int Add(int a, int b) => b + a;");

        var report = await repository.AnalyzeAsync();

        Assert.Equal(["Fixtures.Tests.CalculatorTests.Adds", AlwaysReflective], FixtureRepository.SelectedTests(report));
    }
}

[CollectionDefinition(nameof(FixtureCollection))]
public sealed class FixtureCollection : ICollectionFixture<XunitFixtureRepository>;
