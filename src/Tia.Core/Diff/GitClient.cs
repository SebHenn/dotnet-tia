using Tia.Core.Infrastructure;

namespace Tia.Core.Diff;

public sealed class GitClient : IGitClient
{
    private readonly string _workingDirectory;
    private bool? _isShallow;

    private GitClient(string workingDirectory, string repositoryRoot)
    {
        _workingDirectory = workingDirectory;
        RepositoryRoot = repositoryRoot;
    }

    public string RepositoryRoot { get; }

    public bool IsShallow => _isShallow ??=
        string.Equals(Run("rev-parse", "--is-shallow-repository").StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Discovers the repository containing <paramref name="path"/>, or returns null.</summary>
    /// <remarks>
    /// <para>
    /// The root is reported in the caller's own path namespace, not git's. <c>--show-toplevel</c>
    /// resolves symlinks; MSBuild keeps whatever path it was handed. Under a symlinked checkout the
    /// two disagree - macOS puts temporary directories under <c>/var</c>, which is a symlink to
    /// <c>/private/var</c>, and a junction on Windows or a symlinked CI workspace does the same
    /// thing - so every diff path was combined with a root no document could match.
    /// </para>
    /// <para>
    /// Nothing then reported a problem, because nothing had gone wrong as far as any single step
    /// could tell: the diff resolved, the workspace loaded, and zero files matched zero documents.
    /// The run selected no tests, <c>run</c> printed "nothing was impacted by this diff" and exited
    /// 0. A silent miss reported as success is the one outcome this tool exists to make impossible,
    /// and it needed no exotic setup - analysing a repository through a symlink was enough.
    /// </para>
    /// <para>
    /// Asking how deep the caller is and ascending that far from the path it actually used avoids
    /// canonicalising anything: git already knows the depth, and the answer stays in the namespace
    /// every later comparison is made in.
    /// </para>
    /// </remarks>
    public static GitClient? Discover(string path)
    {
        var probe = new GitClient(path, path);
        var result = probe.Run("rev-parse", "--show-toplevel");
        if (!result.Succeeded)
        {
            return null;
        }

        var toplevel = result.StandardOutput.Trim();
        if (string.IsNullOrEmpty(toplevel))
        {
            return null;
        }

        // "" when the caller is at the root, "tests/Fixtures/" when it is two directories below it.
        var prefix = probe.Run("rev-parse", "--show-prefix");
        var root = prefix.Succeeded ? AscendToRoot(path, prefix.StandardOutput.Trim()) : null;

        return new GitClient(root ?? toplevel, root ?? toplevel);
    }

    /// <summary>
    /// Climbs out of <paramref name="path"/> by as many directories as <paramref name="prefix"/> is
    /// deep, giving the repository root as the caller would have spelled it.
    /// </summary>
    private static string? AscendToRoot(string path, string prefix)
    {
        var current = Path.GetFullPath(path);

        foreach (var _ in prefix.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Path.GetDirectoryName(current) is not { Length: > 0 } parent)
            {
                return null;
            }

            current = parent;
        }

        return Directory.Exists(current) ? current : null;
    }

    public string? ResolveCommit(string revision) => RunForValue("rev-parse", "--verify", "--quiet", revision + "^{commit}");

    public string? MergeBase(string a, string b) => RunForValue("merge-base", a, b);

    public bool IsAncestor(string ancestor, string descendant) =>
        Run("merge-base", "--is-ancestor", ancestor, descendant).ExitCode == 0;

    public string NameStatus(string baseCommit) =>
        RunOrThrow("diff", "--name-status", "-M", "-z", baseCommit);

    private string Hunks(string baseCommit, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        // core.quotePath=false so a non-ASCII path arrives as itself rather than C-escaped, which
        // matters now that the caller matches hunks to files by the path in the header.
        var args = new List<string> { "-c", "core.quotePath=false", "diff", "-U0", "-M", "--no-color", baseCommit, "--" };
        args.AddRange(paths);
        return RunOrThrow([.. args]);
    }

    /// <summary>
    /// One diff covering every path, in chunks small enough to survive a command line.
    /// </summary>
    /// <remarks>
    /// This used to be one <c>git diff</c> per changed file, called from inside a loop, which on a
    /// ten-file change was ten process spawns and most of the measured diff cost. Chunked rather
    /// than passed whole because a large change would otherwise build a command line past the
    /// platform limit - the same constraint the test filters already respect - and rather than
    /// omitting the pathspec entirely, which would diff files nobody asked about.
    /// <para>
    /// Past one call's worth of paths the pathspec is dropped after all. Git pairs renames among
    /// the files it is given, so a diff cut into pieces pairs differently from the whole one that
    /// <c>--name-status</c> reported: a rename whose halves land in different calls reads as an
    /// addition and a deletion, and even one kept together can pair with a different file once an
    /// unrelated deletion is left out. The old side's ranges then collapse to line 1 and a deleted
    /// override is never looked for. One unrestricted diff sees the same file set as the
    /// name-status and pairs the same way; the extra files it returns are never looked up.
    /// </para>
    /// </remarks>
    public IEnumerable<string> HunksInChunks(string baseCommit, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        const int PathsPerCall = 100;

        yield return Hunks(baseCommit, paths.Count <= PathsPerCall ? paths : []);
    }

    public IReadOnlyList<string> UntrackedFiles() =>
    [
        .. RunOrThrow("ls-files", "--others", "--exclude-standard", "-z")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim('\n', '\r').Replace('\\', '/'))
            .Where(p => p.Length > 0),
    ];

    /// <summary>
    /// Whether git tracks <paramref name="path"/>: false for a path outside the repository, and
    /// null when git could not say.
    /// </summary>
    /// <remarks>
    /// <c>:(literal)</c> because the path comes from the user's <c>--cache-dir</c>, and a pathspec
    /// would otherwise read any <c>*</c> or <c>?</c> in it as a pattern.
    /// </remarks>
    public bool? IsTracked(string path)
    {
        var relative = Path.GetRelativePath(RepositoryRoot, Path.GetFullPath(path, RepositoryRoot));
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        var result = Run("ls-files", "-z", "--", ":(literal)" + relative.Replace('\\', '/'));
        return result.Succeeded ? result.StandardOutput.Trim('\0', '\n', '\r').Length > 0 : null;
    }

    public string? ShowFile(string revision, string path)
    {
        var result = Run("show", $"{revision}:{path}");
        return result.Succeeded ? result.StandardOutput : null;
    }

    public string? SubmoduleCommit(string revision, string path)
    {
        // "160000 commit <sha>\t<path>": the mode is what makes it a gitlink rather than a tree.
        var result = Run("ls-tree", "-z", revision, "--", path);
        if (!result.Succeeded)
        {
            return null;
        }

        var entry = result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var fields = entry?.Split('\t', 2)[0].Split(' ');
        return fields is ["160000", "commit", { Length: > 0 } sha] ? sha : null;
    }

    public IGitClient? OpenSubmodule(string path)
    {
        var directory = Path.GetFullPath(Path.Combine(RepositoryRoot, path));

        // A .git file or directory: an uninitialised submodule is an empty directory, and asking
        // git about one would answer for the outer repository.
        if (!Directory.Exists(directory) ||
            !(File.Exists(Path.Combine(directory, ".git")) || Directory.Exists(Path.Combine(directory, ".git"))))
        {
            return null;
        }

        return Discover(directory) is { } submodule &&
               string.Equals(
                   Path.GetFullPath(submodule.RepositoryRoot).TrimEnd(Path.DirectorySeparatorChar),
                   directory.TrimEnd(Path.DirectorySeparatorChar),
                   OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
            ? submodule
            : null;
    }

    public string? CurrentBranch() => RunForValue("rev-parse", "--abbrev-ref", "HEAD");

    public string? HeadCommit() => ResolveCommit("HEAD");

    /// <summary>
    /// How long a git command may take before it is killed.
    /// </summary>
    /// <remarks>
    /// Every command here answers in milliseconds on any repository. The reasons one would not
    /// are all reasons to stop rather than to keep waiting: a credential helper prompting on a
    /// terminal nobody is watching, a stale <c>index.lock</c> left by a crashed editor, a network
    /// filesystem that has gone away. Unbounded, the CLI hangs with no output and no explanation,
    /// which in CI means a job that burns its whole time budget.
    /// </remarks>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    /// <remarks>
    /// <c>GIT_TERMINAL_PROMPT=0</c> turns the commonest cause of a hang into an immediate failure
    /// with a message, which is a better answer than a two-minute wait. <c>GIT_OPTIONAL_LOCKS=0</c>
    /// stops read-only commands taking the index lock at all, so they neither block on another
    /// git process nor leave a lock behind if killed.
    /// </remarks>
    private static readonly Dictionary<string, string> NonInteractive = new(StringComparer.Ordinal)
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_OPTIONAL_LOCKS"] = "0",
    };

    private ProcessResult Run(params string[] args) =>
        ProcessRunner.Run("git", args, _workingDirectory, timeout: CommandTimeout, environment: NonInteractive);

    private string? RunForValue(params string[] args)
    {
        var result = Run(args);
        var text = result.StandardOutput.Trim();
        return result.Succeeded && text.Length > 0 ? text : null;
    }

    private string RunOrThrow(params string[] args)
    {
        var result = Run(args);
        if (!result.Succeeded)
        {
            throw new GitException($"git {string.Join(' ', args)} failed with exit code {result.ExitCode}: {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }
}

public sealed class GitException(string message) : Exception(message);
