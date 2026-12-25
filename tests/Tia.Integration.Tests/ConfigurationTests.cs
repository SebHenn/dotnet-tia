using Tia.Cli;

namespace Tia.Integration.Tests;

public sealed class ConfigurationTests
{
    [Fact]
    public async Task An_edit_inside_a_Release_only_block_selects_its_tests_when_analysed_as_Release()
    {
        // The default configuration reads the RELEASE branch as disabled text, so an edit there is
        // no change to the code the tests ran: nothing is selected for it, and a Release build in
        // CI runs a test the analysis never connected to the edit.
        using var repository = new XunitFixtureRepository();
        repository.Write("Fixtures.Core/Mode.cs", """
            namespace Fixtures.Core;

            public static class Mode
            {
                public static string Name()
                {
            #if RELEASE
                    return "release";
            #else
                    return "debug";
            #endif
                }
            }
            """);
        repository.Write("Fixtures.Tests/ModeTests.cs", """
            using Fixtures.Core;

            namespace Fixtures.Tests;

            public class ModeTests
            {
                [Fact]
                public void The_mode_has_a_name() => Assert.NotEmpty(Mode.Name());
            }
            """);
        TestGit.Run(repository.Root, "add", "-A");
        TestGit.Run(repository.Root, "commit", "-m", "a mode that differs by configuration");

        repository.Edit("Fixtures.Core/Mode.cs", "return \"release\";", "return \"release build\";");

        var report = await repository.AnalyzeAsync(configuration: "Release");

        Assert.True(
            FixtureRepository.SelectedTests(report).Any(test => test.Contains("ModeTests", StringComparison.Ordinal)),
            $"mode {report.Mode}; full-run reasons: {string.Join(" | ", report.FullRunReasons)}");
    }

    [Fact]
    public async Task A_rename_inside_a_Release_only_block_reaches_the_callers_of_the_old_member()
    {
        // The old side of the edit is read under the symbols the project compiles with. Parsed
        // without them, the member in the RELEASE block was disabled text, so nothing of it was
        // found to have gone and its callers were not reached.
        using var repository = new XunitFixtureRepository();
        repository.Write("Fixtures.Core/ModeClock.cs", """
            namespace Fixtures.Core;

            public class ClockBase
            {
                public virtual string Now() => "base";
            }

            #if RELEASE
            public class ReleaseClock : ClockBase
            {
                public override string Now() => "release";
            }
            #endif
            """);
        repository.Write("Fixtures.Tests/ClockTests.cs", """
            using Fixtures.Core;

            namespace Fixtures.Tests;

            public class ClockTests
            {
            #if RELEASE
                [Fact]
                public void The_release_clock_says_release()
                {
                    ClockBase clock = new ReleaseClock();
                    Assert.Equal("release", clock.Now());
                }
            #else
                [Fact]
                public void The_debug_clock_says_base() => Assert.Equal("base", new ClockBase().Now());
            #endif
            }
            """);
        TestGit.Run(repository.Root, "add", "-A");
        TestGit.Run(repository.Root, "commit", "-m", "a clock that exists only in Release");

        repository.Edit("Fixtures.Core/ModeClock.cs", "public override string Now() =>", "public string Now2() =>");

        var report = await repository.AnalyzeAsync(configuration: "Release");

        Assert.True(
            FixtureRepository.SelectedTests(report).Any(test => test.Contains("ClockTests", StringComparison.Ordinal)),
            $"mode {report.Mode}; full-run reasons: {string.Join(" | ", report.FullRunReasons)}");
    }

    [Fact]
    public async Task A_configuration_given_after_the_double_dash_is_the_one_the_analysis_reads()
    {
        // `run -- -c Release` makes `dotnet test` run Release; analysing Debug there read the
        // edited branch as disabled text and selected nothing.
        using var repository = new XunitFixtureRepository();
        repository.Write("Fixtures.Core/Mode.cs", """
            namespace Fixtures.Core;

            public static class Mode
            {
                public static string Name()
                {
            #if RELEASE
                    return "release";
            #else
                    return "debug";
            #endif
                }
            }
            """);
        repository.Write("Fixtures.Tests/ModeTests.cs", """
            using Fixtures.Core;

            namespace Fixtures.Tests;

            public class ModeTests
            {
                [Fact]
                public void The_mode_has_a_name() => Assert.NotEmpty(Mode.Name());
            }
            """);
        TestGit.Run(repository.Root, "add", "-A");
        TestGit.Run(repository.Root, "commit", "-m", "a mode that differs by configuration");
        repository.Edit("Fixtures.Core/Mode.cs", "return \"release\";", "return \"release build\";");

        var output = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(output);
        try
        {
            await Cli.InvokeAsync(["run", "--dry-run", "--base", "HEAD", "--no-cache", "--no-server", "--path", repository.AnalysisRoot, "--solution", repository.SolutionPath, "--", "-c", "Release"]);
        }
        finally
        {
            Console.SetOut(previous);
        }

        Assert.Contains("ModeTests", output.ToString(), StringComparison.Ordinal);
    }
}
