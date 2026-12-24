using System.Text;
using Tia.Core.Diff;

namespace Tia.Integration.Tests;

public sealed class LargeDiffTests
{
    [Fact]
    public void A_diff_of_more_than_one_call_of_paths_keeps_every_renames_old_side_ranges()
    {
        // Paths go to git a hundred at a time. A rename whose two paths landed in different calls
        // read as an addition plus a deletion, so the line it removed was never looked for.
        var root = Path.Combine(Path.GetTempPath(), "tia-large-diff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestGit.Init(root);
            Directory.CreateDirectory(Path.Combine(root, "old"));
            Directory.CreateDirectory(Path.Combine(root, "new"));
            Directory.CreateDirectory(Path.Combine(root, "src"));
            Directory.CreateDirectory(Path.Combine(root, "a"));

            string Body(string name, int skip = -1) =>
                string.Join('\n', Enumerable.Range(1, 100).Where(i => i != skip).Select(i => $"// {name} line {i} " + new string('x', 20))) + "\n";

            for (var i = 0; i < 60; i++)
            {
                File.WriteAllText(Path.Combine(root, "old", $"R{i}.cs"), Body($"r{i}"), Encoding.UTF8);
            }

            for (var i = 0; i < 50; i++)
            {
                File.WriteAllText(Path.Combine(root, "src", $"M{i}.cs"), Body($"m{i}"), Encoding.UTF8);
            }

            // Sorts before everything else, so the pairs after it start at an odd path and one of
            // them straddles the hundredth.
            File.WriteAllText(Path.Combine(root, "a", "First.cs"), Body("first"), Encoding.UTF8);

            TestGit.Run(root, "add", "-A");
            TestGit.Run(root, "commit", "-m", "base");

            for (var i = 0; i < 60; i++)
            {
                File.Delete(Path.Combine(root, "old", $"R{i}.cs"));
                File.WriteAllText(Path.Combine(root, "new", $"R{i}.cs"), Body($"r{i}", skip: 51), Encoding.UTF8);
            }

            for (var i = 0; i < 50; i++)
            {
                File.WriteAllText(Path.Combine(root, "src", $"M{i}.cs"), Body($"m{i}", skip: 7), Encoding.UTF8);
            }

            File.WriteAllText(Path.Combine(root, "a", "First.cs"), Body("first", skip: 3), Encoding.UTF8);

            TestGit.Run(root, "add", "-A");

            var diff = new DiffResolver(GitClient.Discover(root)!).Resolve("HEAD").Diff!;

            var renames = diff.Files.Where(f => f.OldPath is not null).ToList();
            Assert.Equal(60, renames.Count);
            Assert.All(renames, file => Assert.Equal([new LineRange(51, 51)], file.OldLines));
        }
        finally
        {
            // Git writes its objects read-only, which Windows will not delete as they are.
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(root, recursive: true);
        }
    }
}
