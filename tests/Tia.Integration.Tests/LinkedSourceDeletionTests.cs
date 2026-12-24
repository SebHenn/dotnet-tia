namespace Tia.Integration.Tests;

public sealed class LinkedSourceDeletionTests
{
    [Fact]
    public async Task Deleting_a_source_file_globbed_from_outside_every_project_folder_selects_the_tests_that_called_it()
    {
        using var repository = Linked();

        File.Delete(repository.PathOf("Shared", "Special.cs"));

        await AssertNameTestsSelected(repository, expectFullRun: false);
    }

    [Fact]
    public async Task Moving_such_a_file_out_of_the_compilation_selects_them_too()
    {
        using var repository = Linked();

        Directory.CreateDirectory(repository.PathOf("docs"));
        File.Move(repository.PathOf("Shared", "Special.cs"), repository.PathOf("docs", "Special.cs"));

        await AssertNameTestsSelected(repository, expectFullRun: false);
    }

    [Fact]
    public async Task Deleting_one_that_no_project_is_shown_to_compile_runs_everything()
    {
        // The evaluation reads items as the project files state them, so "nobody compiled it" is
        // not proof the file was data; the answer that cannot miss is a full run, with the reason.
        using var repository = Linked();
        Directory.CreateDirectory(repository.PathOf("docs"));
        repository.Write("docs/Sample.cs", "namespace Docs; public class Sample { }");
        TestGit.Run(repository.Root, "add", "-A");
        TestGit.Run(repository.Root, "commit", "-m", "a sample nobody compiles");

        File.Delete(repository.PathOf("docs", "Sample.cs"));

        var report = await repository.AnalyzeAsync();

        Assert.Contains(report.FullRunReasons, reason => reason.Contains("docs/Sample.cs", StringComparison.Ordinal));
    }

    /// <summary>
    /// A fresh repository, not the shared one: the setup is committed, which would leak into every
    /// other test. Fixtures.Core globs ../Shared, and Shared/Special.cs holds an extension method
    /// that a call binds to. With it gone the call binds to the general one instead, so everything
    /// still compiles and the test fails. The file lies under no project folder.
    /// </summary>
    private static XunitFixtureRepository Linked()
    {
        var repository = new XunitFixtureRepository();

        repository.Edit("Fixtures.Core/Fixtures.Core.csproj", "</PropertyGroup>",
            "</PropertyGroup>\n\n  <ItemGroup>\n    <Compile Include=\"../Shared/**/*.cs\" />\n  </ItemGroup>");
        repository.Write("Fixtures.Core/GeneralExtensions.cs", """
            namespace Fixtures.Core;

            public static class GeneralExtensions
            {
                public static string Name(this object value) => "general";
            }
            """);
        Directory.CreateDirectory(repository.PathOf("Shared"));
        repository.Write("Shared/Special.cs", """
            namespace Fixtures.Core;

            public static class SpecialExtensions
            {
                public static string Name(this Counter value) => "special";
            }
            """);
        repository.Write("Fixtures.Tests/NameTests.cs", """
            using Fixtures.Core;

            namespace Fixtures.Tests;

            public class NameTests
            {
                [Fact]
                public void The_counter_has_its_own_name() => Assert.Equal("special", new Counter().Name());
            }
            """);
        TestGit.Run(repository.Root, "add", "-A");
        TestGit.Run(repository.Root, "commit", "-m", "link Shared");
        return repository;
    }

    private static async Task AssertNameTestsSelected(XunitFixtureRepository repository, bool expectFullRun)
    {
        var report = await repository.AnalyzeAsync();

        Assert.Equal(expectFullRun, report.FullRunReasons.Count > 0);
        Assert.True(
            FixtureRepository.SelectedTests(report).Any(test => test.Contains("NameTests", StringComparison.Ordinal)),
            $"mode {report.Mode}; full-run reasons: {string.Join(" | ", report.FullRunReasons)}");
    }
}
