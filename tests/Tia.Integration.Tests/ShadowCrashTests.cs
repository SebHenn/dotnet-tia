using Tia.Workspace.Harness;

namespace Tia.Integration.Tests;

public sealed class ShadowCrashTests
{
    [Fact]
    public async Task A_suite_whose_test_host_crashed_is_not_reported_green()
    {
        // A host that dies leaves a partial TRX, and exits non-zero. Reading that as "the tests in
        // it passed" printed NOTHING AT RISK for a suite that never finished.
        using var repository = new XunitFixtureRepository();
        repository.Write("Fixtures.NUnitTests/CrashTests.cs", """
            namespace Fixtures.NUnitTests;

            public class CrashTests
            {
                [NUnit.Framework.Test]
                public void Takes_the_test_host_down() => System.Environment.FailFast("tia test: the host dies here");
            }
            """);
        TestGit.Run(repository.Root, "add", "-A");
        TestGit.Run(repository.Root, "commit", "-m", "a test that kills its host");

        repository.Edit("Fixtures.Core/Calculator.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => b + a;");

        var cache = Directory.CreateTempSubdirectory("tia-shadow-crash-").FullName;
        try
        {
            var result = await new ShadowRunner(repository.ServerOptions(cache), _ => { }).RunAsync(TestContext.Current.CancellationToken);

            Assert.Equal(ShadowVerdict.Inconclusive, result.Verdict);
            Assert.Contains("crashed", result.InconclusiveReason, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(cache, recursive: true);
        }
    }
}
