using System.Text;
using Tia.DeadCode;

namespace Tia.Core.Tests;

public sealed class FixApplierTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tia-fix-applier-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string name, byte[] bytes)
    {
        File.WriteAllBytes(Path.Combine(_root, name), bytes);
        return Path.Combine(_root, name);
    }

    [Fact]
    public void A_file_that_is_not_UTF_8_is_left_out_and_says_why()
    {
        Write("Utf8.cs", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("class A { }")]);
        Write("Utf16.cs", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("class B { }")]);
        // Windows-1252 "é" is a lone 0xE9, which is not valid UTF-8 and has no byte-order mark to say so.
        Write("Latin1.cs", [.. Encoding.ASCII.GetBytes("// caf"), 0xE9, .. Encoding.ASCII.GetBytes("\nclass C { }")]);

        var inputs = FixApplier.Read(_root, ["Utf8.cs", "Utf16.cs", "Latin1.cs"]);

        Assert.Equal([Path.Combine(_root, "Utf8.cs")], inputs.Originals.Keys);
        Assert.Equal(["Latin1.cs", "Utf16.cs"], inputs.Left.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_fix_that_is_cancelled_or_fails_gives_every_byte_back()
    {
        byte[] original = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("class A { int x; }\r\n")];
        var path = Write("A.cs", original);
        var inputs = FixApplier.Read(_root, ["A.cs"]);
        IReadOnlyDictionary<string, string> texts = new Dictionary<string, string> { ["A.cs"] = "class A { }\r\n" };

        // Cancelled while the build ran: the exception still propagates, after the files are back.
        Assert.Throws<OperationCanceledException>(() =>
            FixApplier.Apply(_root, texts, inputs.Originals, () =>
            {
                Assert.NotEqual(original, File.ReadAllBytes(path));
                throw new OperationCanceledException();
            }));
        Assert.Equal(original, File.ReadAllBytes(path));

        Assert.False(FixApplier.Apply(_root, texts, inputs.Originals, () => false));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_fix_that_builds_is_kept_with_its_byte_order_mark()
    {
        var path = Write("A.cs", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("class A { int x; }")]);
        var inputs = FixApplier.Read(_root, ["A.cs"]);

        Assert.True(FixApplier.Apply(_root, new Dictionary<string, string> { ["A.cs"] = "class A { }" }, inputs.Originals, () => true));

        Assert.Equal([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("class A { }")], File.ReadAllBytes(path));
    }
}
