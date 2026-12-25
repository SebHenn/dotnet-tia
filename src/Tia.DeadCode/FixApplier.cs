using System.Text;

namespace Tia.DeadCode;

/// <summary>The files a fix may rewrite, as the bytes they hold now, and the ones it must leave alone.</summary>
/// <param name="Originals">Full path to the exact bytes on disk.</param>
/// <param name="Left">Files kept as they are, relative path to why.</param>
public sealed record FixInputs(IReadOnlyDictionary<string, byte[]> Originals, IReadOnlyDictionary<string, string> Left);

/// <summary>Writes a planned fix and puts the files back whenever it is not kept.</summary>
/// <remarks>
/// With <c>--allow-dirty</c> the originals exist nowhere but memory, so a fix that stops half way -
/// Ctrl+C during the build, an exception, a build that fails - must give every byte back or it leaves
/// deletions mixed into uncommitted work that git cannot separate.
/// </remarks>
public static class FixApplier
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reads the bytes of every file the plan rewrites. A file that is not UTF-8 - UTF-16, or a
    /// legacy code page - is left out: text read as UTF-8 and written back would be damaged.
    /// </summary>
    public static FixInputs Read(string root, IEnumerable<string> files)
    {
        var originals = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var left = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var full = Path.GetFullPath(file, root);
            var bytes = File.ReadAllBytes(full);
            if (bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..])
            {
                left[file] = "it is not UTF-8";
            }
            else if (!IsUtf8(bytes))
            {
                left[file] = "it is not valid UTF-8, so it is probably a legacy code page";
            }
            else
            {
                originals[full] = bytes;
            }
        }

        return new FixInputs(originals, left);
    }

    /// <summary>
    /// Writes <paramref name="texts"/> over the originals, runs <paramref name="build"/>, and keeps
    /// the result only when it returns true. Any other end - a false, an exception, a cancellation -
    /// restores every file first.
    /// </summary>
    public static bool Apply(
        string root,
        IReadOnlyDictionary<string, string> texts,
        IReadOnlyDictionary<string, byte[]> originals,
        Func<bool> build)
    {
        var kept = false;
        try
        {
            foreach (var (file, text) in texts)
            {
                var full = Path.GetFullPath(file, root);
                if (!originals.TryGetValue(full, out var bytes))
                {
                    continue;
                }

                // Same encoding as the file had: a byte-order mark must still be there.
                var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: bytes is [0xEF, 0xBB, 0xBF, ..]);
                File.WriteAllBytes(full, [.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);
            }

            kept = build();
            return kept;
        }
        finally
        {
            if (!kept)
            {
                Restore(originals);
            }
        }
    }

    public static void Restore(IReadOnlyDictionary<string, byte[]> originals)
    {
        foreach (var (full, bytes) in originals)
        {
            File.WriteAllBytes(full, bytes);
        }
    }

    private static bool IsUtf8(byte[] bytes)
    {
        try
        {
            Strict.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
