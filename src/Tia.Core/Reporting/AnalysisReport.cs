using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tia.Core.Reporting;

public sealed record WideningEvent(string Cause, string Scope, string Detail);

/// <summary>A changed file that <c>ignorePaths</c> in <c>tia.json</c> left out of the analysis (#170).</summary>
public sealed record IgnoredFile
{
    /// <summary>Relative to the repository root, with forward slashes.</summary>
    public required string Path { get; init; }

    /// <summary>The pattern that matched it, as written in the file.</summary>
    public required string Pattern { get; init; }
}

public sealed record DiffSummary
{
    public required int FileCount { get; init; }

    public required int CSharpFileCount { get; init; }

    public required int ChangedSymbolCount { get; init; }

    public IReadOnlyList<string> Files { get; init; } = [];
}

/// <summary>
/// Where the analysis time went. Worth reporting rather than profiling for: this tool competes
/// with the suite it is trying to avoid running, so its own cost is a product concern.
/// </summary>
/// <remarks>
/// <para>
/// Two kinds of number, and mixing them up gives wrong answers about where time goes. A
/// <c>…Seconds</c> field is <b>wall-clock</b>, measured once around a region. A <c>…CpuSeconds</c>
/// field is a <b>sum across threads</b>: the work happens inside the parallel rebuild in
/// <c>GraphBuilder</c>, so on an eight-core machine it can legitimately read eight times the
/// wall-clock phase that contains it.
/// </para>
/// <para>
/// The distinction is not cosmetic. These fields were all named alike and all accumulated, so a
/// two-project rebuild reported a cross-thread sum as if it were a duration - and any optimisation
/// judged by that number would be judged against arithmetic rather than against the clock.
/// </para>
/// </remarks>
public sealed record PhaseTimings
{
    /// <summary>Opening the solution and evaluating every project. Wall-clock.</summary>
    public double WorkspaceLoadSeconds { get; init; }

    /// <summary>MSBuild evaluating every project. Part of <see cref="WorkspaceLoadSeconds"/>.</summary>
    public double SolutionOpenSeconds { get; init; }

    /// <summary>
    /// Evaluating each project a second time to read the properties that decide its runner. Part of
    /// <see cref="WorkspaceLoadSeconds"/>, and measured separately because it is a second
    /// evaluation of work the workspace load already did once: if it ever stops being cheap, this
    /// is the number that says so rather than a vague slowdown.
    /// </summary>
    public double PropertyEvaluationSeconds { get; init; }

    /// <summary>Resolving the diff and mapping it onto declarations. Wall-clock.</summary>
    public double DiffSeconds { get; init; }

    /// <summary>
    /// Mapping the diff's changed lines onto changed symbols: fetching each file's old side,
    /// comparing trees, and binding what changed.
    /// </summary>
    /// <remarks>
    /// Added because it was invisible and large. On a 3-project repository with 10 changed files,
    /// a warm run took 6.50 s of which the timed phases accounted for 3.94 s - and the missing
    /// 2.56 s was all here. The tool's own lesson about <see cref="CompileCheckCpuSeconds"/>
    /// applies to an absent timing as much as to a zero one: an unattributed phase reads as a
    /// phase that costs nothing, and this was the largest single cost in the run.
    /// </remarks>
    public double ChangeResolutionSeconds { get; init; }

    /// <summary>
    /// Reading the base revision's copy of each changed file. Part of
    /// <see cref="ChangeResolutionSeconds"/>, and one <c>git</c> process per file, run concurrently.
    /// </summary>
    public double OldSideFetchSeconds { get; init; }

    /// <summary>
    /// Deciding whether a changed file moved any token at all. Part of
    /// <see cref="ChangeResolutionSeconds"/>, and charged once per file per target framework,
    /// because it parses both revisions under that framework's own preprocessor symbols.
    /// </summary>
    public double TriviaCheckSeconds { get; init; }

    /// <summary>
    /// Matching the base revision's declarations onto current symbols, which is how a deletion or
    /// a rename is found at all. Part of <see cref="ChangeResolutionSeconds"/>.
    /// </summary>
    public double OldSideResolveSeconds { get; init; }

    /// <summary>
    /// Evaluating projects through MSBuild to find which of them embed or copy a changed file from
    /// outside their own folder (#123). Part of <see cref="ChangeResolutionSeconds"/>, and zero
    /// unless the diff holds a file no project owns by folder or by anything the workspace shows.
    /// </summary>
    public double LinkedItemEvaluationSeconds { get; init; }

    /// <summary>Joining route templates to the members that name them. Cross-project, after the merge.</summary>
    public double RouteSeedSeconds { get; init; }

    /// <summary>Deciding which cached fragments can be reused. Wall-clock.</summary>
    public double FingerprintSeconds { get; init; }

    /// <summary>
    /// Building the graph: everything from reusing or rebuilding fragments to merging them.
    /// Wall-clock, and the parent of every <c>CpuSeconds</c> field below except the generator probe.
    /// </summary>
    public double GraphSeconds { get; init; }

    /// <summary>Traversing from the changed symbols. Wall-clock.</summary>
    public double SelectionSeconds { get; init; }

    /// <summary>
    /// Finding the changed symbols no test reaches (#70): one traversal for each symbol the
    /// selection's own traversal could not settle. Wall-clock.
    /// </summary>
    public double UntestedSeconds { get; init; }

    /// <summary>
    /// Reading every document back off disk to see which moved, under <c>tia watch</c> only. Zero
    /// on a one-shot run, which has no previous snapshot to compare against.
    /// </summary>
    public double RefreshSeconds { get; init; }

    /// <summary>Finding HTTP route mentions while each project's compilation is already in hand.</summary>
    public double RouteScanCpuSeconds { get; init; }

    /// <summary>
    /// Reading which concrete types each member can obtain, under <c>--type-flow</c> only. A second
    /// semantic pass over trees the graph walk has already bound, so it is the number that says
    /// whether the sharper bound pays for itself.
    /// </summary>
    public double TypeFlowScanCpuSeconds { get; init; }

    /// <summary>Propagating those facts across the merged graph to a fixpoint. Wall-clock.</summary>
    public double TypeFlowResolveSeconds { get; init; }

    /// <summary>
    /// Roslyn producing compilations - parsing every document and building the declaration table.
    /// Charged to whichever phase first touches a project's compilation, which is
    /// <see cref="FingerprintSeconds"/> for a project whose surface must be re-hashed and
    /// <see cref="GraphSeconds"/> for the rest. Not part of the workspace load: compilations are
    /// deliberately lazy, and a warm run realises only the ones it has to.
    /// </summary>
    public double CompilationCpuSeconds { get; init; }

    /// <summary>
    /// Running source generators to see what they emit, and nothing else. The compilation this
    /// needs is realised before the timer starts and charged to
    /// <see cref="CompilationCpuSeconds"/>, because it used to be charged here - which reported a
    /// project being parsed as the price of its generators, and put a phase on the plan that was
    /// never there.
    /// </summary>
    public double GeneratorProbeSeconds { get; init; }

    /// <summary>Binding every syntax tree to produce the reference edges.</summary>
    public double GraphWalkCpuSeconds { get; init; }

    /// <summary>Finding the reflecting and serializing sites in every rebuilt project.</summary>
    public double ReflectionScanCpuSeconds { get; init; }

    /// <summary>Discovering test methods in rebuilt test projects.</summary>
    public double TestDiscoveryCpuSeconds { get; init; }

    /// <summary>Hashing the declaration surface of projects whose content changed.</summary>
    public double SurfaceHashCpuSeconds { get; init; }

    /// <summary>Asking each rebuilt project for its first declaration-level error.</summary>
    public double CompileCheckCpuSeconds { get; init; }

    /// <summary>
    /// Binding every body in each rebuilt project, to record which files did not compile. Charged
    /// here so that a later run can answer the same question for a changed file from the fragment
    /// instead of producing a compilation to ask it again.
    /// </summary>
    public double FileDiagnosticsCpuSeconds { get; init; }
}

public sealed record GraphSummary
{
    public required int Types { get; init; }

    public required int Members { get; init; }

    public required int Edges { get; init; }

    public required bool FromCache { get; init; }

    public required int ProjectsRebuilt { get; init; }

    public required int ProjectsReused { get; init; }
}

/// <summary>
/// The nearest slice of a project's selection, offered as its own invocation so a likely failure
/// surfaces before the whole selection has run.
/// </summary>
/// <remarks>
/// Present whenever the selection <i>can</i> be divided safely, which is a question about filter
/// syntax and is settled during analysis. Whether it <i>should</i> be is a question about time -
/// an extra invocation costs process start and a build check - and is settled by <c>run</c>
/// against the ledger, because only a command that has watched the suite knows what a wave saves.
/// So this being set does not mean two invocations happened.
/// </remarks>
public sealed record RunWave
{
    public required int TestCount { get; init; }

    /// <summary>Arguments selecting the wave. Replaces <see cref="ProjectSelection.FilterArguments"/>.</summary>
    public required IReadOnlyList<string> FilterArguments { get; init; }

    /// <summary>
    /// Arguments selecting everything else that was selected. Empty when the project runs whole,
    /// which only a <see cref="LastFailed"/> wave does: the failed tests then run once more there.
    /// </summary>
    public required IReadOnlyList<string> RemainderFilterArguments { get; init; }

    /// <summary>
    /// The wave is the classes of tests that failed last time, from <c>run --failed-first</c>,
    /// rather than the tests nearest the change (#72). <c>run</c> always takes it.
    /// </summary>
    public bool LastFailed { get; init; }
}

/// <summary>
/// A test project in a language the engine does not analyse - F#, VB - which can only be run
/// whole or not at all (#44).
/// </summary>
/// <remarks>
/// Kept apart from <see cref="AnalysisReport.Projects"/>: nothing in it was selected, its tests
/// were never counted, and adding it there would put a project with no known tests into every
/// selection ratio. It used to be in neither, so not even a full run ran it.
/// </remarks>
public sealed record UnanalysedTestProject
{
    public required string Name { get; init; }

    /// <summary>The language the workspace reported, such as <c>F#</c> or <c>Visual Basic</c>.</summary>
    public required string Language { get; init; }

    public required string ProjectPath { get; init; }

    /// <summary>
    /// <see cref="ProjectPath"/> relative to the repository root, with forward slashes, so that a
    /// report can be run from another checkout (#129). Null when the project is outside it.
    /// </summary>
    public string? RelativeProjectPath { get; init; }

    /// <summary>
    /// The name of the assembly it builds, without extension, as test results name it (#130). Null
    /// when the workspace did not say.
    /// </summary>
    public string? Assembly { get; init; }

    /// <summary>Whether <c>run</c> invokes it, unfiltered.</summary>
    public required bool Runs { get; init; }

    public required string Reason { get; init; }
}

/// <summary>One test project's tests, under <c>--report-inventory</c> (#129).</summary>
public sealed record InventoryProject
{
    public required string Project { get; init; }

    /// <summary>The test framework, as <see cref="ProjectSelection.Framework"/> names it.</summary>
    public required string Framework { get; init; }

    public required IReadOnlyList<InventoryTest> Tests { get; init; }
}

/// <summary>A test method, in the parts its fully qualified name is made of.</summary>
public sealed record InventoryTest
{
    public required string Namespace { get; init; }

    /// <summary>Including any nesting, with <c>+</c> between the classes.</summary>
    public required string ClassName { get; init; }

    public required string MethodName { get; init; }

    public bool Parameterized { get; init; }

    /// <summary>
    /// The runner reports the class under a name with its fixture or type arguments in it, so a
    /// reader matching results to this test has to ignore them. NUnit only.
    /// </summary>
    public bool ParameterizedFixture { get; init; }
}

/// <summary>
/// A test project a selective run leaves out whole without listing its tests, under
/// <c>--report-skipped</c> (#130).
/// </summary>
/// <remarks>
/// An F# or VB project's tests are never enumerated, so <see cref="SkippedTests"/> cannot name them,
/// and a failure of one would match nothing. A reader matches its failures by
/// <see cref="Assembly"/> instead: TRX names it in <c>UnitTest@storage</c>, JUnit usually in
/// <c>testsuite@name</c>.
/// </remarks>
public sealed record SkippedProject
{
    public required string Project { get; init; }

    /// <summary>The name of the assembly it builds, without extension. Null when unknown.</summary>
    public string? Assembly { get; init; }

    public required string Reason { get; init; }
}

/// <summary>Which part of a split run this report describes, under <c>--shard</c> (#73).</summary>
public sealed record ShardInfo
{
    /// <summary>From 1.</summary>
    public required int Index { get; init; }

    public required int Count { get; init; }

    /// <summary>What every shard runs between them; <see cref="AnalysisReport.SelectedTests"/> is this one's part.</summary>
    public required int SelectedAcrossShards { get; init; }

    /// <summary><c>tests</c> when shards were balanced by test count, <c>durations</c> by a recorded record (#91).</summary>
    public string Weighting { get; init; } = "tests";

    /// <summary>
    /// The record's fingerprint, under <c>--shard-durations</c>. Every shard of one run has to show
    /// the same one: shards that divided by different records disagree about who runs what.
    /// </summary>
    public string? DurationsFingerprint { get; init; }

    /// <summary>What this shard's tests took by the record, under <c>--shard-durations</c>.</summary>
    public double? EstimatedSeconds { get; init; }
}

/// <summary>The tests of one project a selective run leaves out, under <c>--report-skipped</c> (#75).</summary>
public sealed record SkippedTests
{
    public required string Project { get; init; }

    /// <summary>Fully qualified, as the selection names them, sorted.</summary>
    public required IReadOnlyList<string> Tests { get; init; }
}

/// <summary>A changed symbol from which no test can be reached (#70).</summary>
public sealed record UntestedChange
{
    /// <summary>The symbol as a reader would write it, such as <c>App.OrderService.Refund(Order)</c>.</summary>
    public required string Symbol { get; init; }

    public required string Project { get; init; }

    /// <summary>A file declaring it, relative to the repository root with forward slashes.</summary>
    public string? File { get; init; }

    /// <summary>The 1-based line its declaration starts on in <see cref="File"/>, when known (#92).</summary>
    public int? Line { get; init; }
}

public sealed record ProjectSelection
{
    public required string Name { get; init; }

    public required string ProjectPath { get; init; }

    /// <summary>
    /// <see cref="ProjectPath"/> relative to the repository root, with forward slashes, so that a
    /// report can be run from another checkout, on another OS (#129). Null when the project is
    /// outside the repository.
    /// </summary>
    public string? RelativeProjectPath { get; init; }

    /// <summary>
    /// The built test assembly, when the project produces one. Emitted for consumers of
    /// <c>--json</c> that invoke a runner directly rather than going through <c>dotnet test</c>;
    /// nothing inside the tool reads it, and it is the only path in the report that answers
    /// "where is the thing that would execute".
    /// </summary>
    public string? AssemblyPath { get; init; }

    public required string Framework { get; init; }

    public required string Runner { get; init; }

    /// <summary>
    /// The target framework this entry covers when its project declares several, and the
    /// <c>--framework</c> its invocation passes; null for a project with one (#67).
    /// </summary>
    public string? TargetFramework { get; init; }

    /// <summary>
    /// <c>evaluated</c> when MSBuild computed this project's properties, <c>project-xml</c> when
    /// evaluation could not open it and the literal read was used instead. The second is a
    /// degraded answer - conditions and SDK-supplied properties are invisible to it - so which one
    /// applied is worth knowing when runner detection surprises you.
    /// </summary>
    public string PropertySource { get; init; } = "evaluated";

    /// <summary>
    /// Whether the runner can be asked for TRX without failing the run, which is what
    /// <c>run --failed-first</c> records failures from (#72).
    /// </summary>
    public bool WritesTrx { get; init; }

    /// <summary>
    /// Whether the project names a RunSettings file of its own, which rules out passing a VSTest
    /// filter in a generated one (#90).
    /// </summary>
    public bool HasRunSettings { get; init; }

    public required int TotalTests { get; init; }

    public required int SelectedTests { get; init; }

    /// <summary>False when the project runs unfiltered - either because nearly everything was
    /// selected, or because the filter would exceed the platform command-line limit and could not
    /// be passed in a file instead.</summary>
    public required bool Filtered { get; init; }

    public string? UnfilteredReason { get; init; }

    /// <summary>Arguments to append to <c>dotnet test &lt;project&gt;</c>, dialect-specific.</summary>
    public IReadOnlyList<string> FilterArguments { get; init; } = [];

    /// <summary>
    /// True when <see cref="FilterArguments"/> are too long for the command line and <c>run</c>
    /// passes them in a file instead (#90): a response file after <c>--</c> on
    /// Microsoft.Testing.Platform, a RunSettings <c>TestCaseFilter</c> on VSTest. Anything else that
    /// builds a command from this report has to do the same.
    /// </summary>
    public bool FilterInFile { get; init; }

    /// <summary>The nearest slice this project could run first, or null when it cannot be divided.</summary>
    public RunWave? FirstWave { get; init; }

    /// <summary>Why the selection cannot be divided, when it is filtered and was not.</summary>
    public string? UnsplitReason { get; init; }

    /// <summary>
    /// In run order - nearest to the change first, ties broken on the name - not alphabetical.
    /// </summary>
    public IReadOnlyList<string> Tests { get; init; } = [];
}

/// <summary>The complete result of an analysis, and the shape of <c>--json</c>.</summary>
public sealed record AnalysisReport
{
    /// <summary>
    /// The version of every JSON document the commands write, this report's included (#44). It
    /// goes up when a field is removed, renamed or changes meaning, so a consumer can refuse a
    /// shape it was not written for rather than misread it. Adding a field does not change it.
    /// </summary>
    public const int SchemaVersion = 1;

    /// <summary>The first field of the JSON, so that a consumer can check it before reading on.</summary>
    [JsonPropertyName("schemaVersion")]
    [JsonPropertyOrder(-1)]
    public int Schema => SchemaVersion;

    /// <summary><c>selective</c> or <c>full</c>.</summary>
    public required string Mode { get; init; }

    /// <summary>
    /// The dotnet-tia that wrote this, as <c>--version</c> prints it (#129). <c>run --from-report</c>
    /// executes a report only with the version that made it: a selection is what one version of the
    /// engine decided, and another version's filters and runner handling may not agree with it.
    /// </summary>
    public string? ToolVersion { get; init; }

    public required string BaseRef { get; init; }

    public string? BaseCommit { get; init; }

    public string? HeadCommit { get; init; }

    /// <summary>
    /// Which <c>dotnet test</c> command this repository gets - <c>VsTest</c> or
    /// <c>MicrosoftTestingPlatform</c>. Repository-wide, set by <c>global.json</c>, and separate
    /// from any project's runner: the two commands take the project and the filter in different
    /// places.
    /// </summary>
    public string DotnetTestMode { get; init; } = "VsTest";

    /// <summary>
    /// Which MSBuild read the projects, or null when none could be registered. The tool installs
    /// on .NET 9 and later but can only analyse what the SDK it finds is able to load, so on a
    /// machine with more than one installed this is the difference between a result and a puzzle.
    /// </summary>
    public string? MSBuild { get; init; }

    /// <summary>
    /// The solution or project that was analysed, relative to the repository root and written with
    /// forward slashes, or null when the analysis failed before one was settled on.
    /// </summary>
    /// <remarks>
    /// Recorded whether it was discovered or given (issue #37). A selection is a statement about one
    /// solution's test projects, and when discovery chose it the choice used to appear only in a
    /// verbose log line - so a report read later, or by another program, could not say which suite
    /// it had narrowed.
    /// </remarks>
    public string? Solution { get; init; }

    /// <summary>Why the whole suite has to run. Empty in selective mode.</summary>
    public IReadOnlyList<string> FullRunReasons { get; init; } = [];

    /// <summary>
    /// Reasons the workspace did not resolve enough for any of this to mean anything. A subset of
    /// <see cref="FullRunReasons"/>, because such a load forces a full run too - but a different
    /// kind of statement, and the reason it is carried separately.
    /// </summary>
    /// <remarks>
    /// A full run is an <i>answer</i>: the tool could not narrow the suite, so it runs all of it.
    /// This is the absence of one. When a test project resolves no test symbols the full run
    /// executes nothing, the selection ratio is a division by a zero total, and every command
    /// downstream reports success having observed an empty set - which is why the commands that
    /// read this refuse to report anything at all rather than report it confidently.
    /// </remarks>
    public IReadOnlyList<string> LoadFailures { get; init; } = [];

    /// <summary>Every scope expansion applied, so conservatism is never silent.</summary>
    public IReadOnlyList<WideningEvent> Widenings { get; init; } = [];

    /// <summary>
    /// The <c>tia.json</c> this analysis read, relative to the repository root, or null when there
    /// was none (#170).
    /// </summary>
    public string? Config { get; init; }

    /// <summary>
    /// Changed files that <c>ignorePaths</c> left out, so they selected nothing (#170). The one
    /// rule here that narrows, so it is listed on every run it applied to, a full run included.
    /// </summary>
    public IReadOnlyList<IgnoredFile> IgnoredFiles { get; init; } = [];

    public DiffSummary Diff { get; init; } = new() { FileCount = 0, CSharpFileCount = 0, ChangedSymbolCount = 0 };

    public GraphSummary Graph { get; init; } = new()
    {
        Types = 0, Members = 0, Edges = 0, FromCache = false, ProjectsRebuilt = 0, ProjectsReused = 0,
    };

    public required int TotalTests { get; init; }

    /// <summary>
    /// Tests the graph selected. This is the engine's precision.
    /// </summary>
    public int ImpactedTests { get; init; }

    /// <summary>
    /// Tests that will actually run. Higher than <see cref="ImpactedTests"/> whenever a project
    /// runs unfiltered - because the selection covers most of it, or because the filter would not
    /// fit on a command line - so the two must not be conflated when judging the tool.
    /// </summary>
    public required int SelectedTests { get; init; }

    public IReadOnlyList<ProjectSelection> Projects { get; init; } = [];

    /// <summary>
    /// Set under <c>--shard</c>: <see cref="Projects"/> and <see cref="SelectedTests"/> are then this
    /// shard's part, and everything else describes the whole analysis (#73).
    /// </summary>
    public ShardInfo? Shard { get; init; }

    /// <summary>
    /// Under <c>--report-skipped</c>, the tests this run will not execute, per test project - so a
    /// later failure of one of them can be recognised as a selection miss, by
    /// ci-failure-intelligence or anything else that reads it (#75). Null when not asked for,
    /// because on a large suite it is most of the document. Empty on a full run, which skips
    /// nothing. A test a filter matches beyond the selection runs, so it is not listed.
    /// </summary>
    public IReadOnlyList<SkippedTests>? SkippedTests { get; init; }

    /// <summary>
    /// Under <c>--report-skipped</c>, the test projects this run leaves out whole whose tests
    /// <see cref="SkippedTests"/> cannot list, because they were never enumerated - an F# or VB
    /// project nothing it references reached (#130). Like <see cref="SkippedTests"/> it describes
    /// the whole analysis, so a project another shard runs is not in it. Null when not asked for,
    /// empty on a full run.
    /// </summary>
    public IReadOnlyList<SkippedProject>? SkippedProjects { get; init; }

    /// <summary>
    /// Test projects in a language the engine does not analyse, and whether <c>run</c> invokes
    /// each one whole. Their tests are in no count above.
    /// </summary>
    public IReadOnlyList<UnanalysedTestProject> UnanalysedTestProjects { get; init; } = [];

    /// <summary>
    /// Under <c>--report-inventory</c>, every test of every analysed test project (#129). A report
    /// carries only the tests it selected, and dividing a selection into shards needs the rest:
    /// <c>run --from-report --shard</c> reads them here. Null when not asked for, because on a
    /// large suite it is most of the document.
    /// </summary>
    public IReadOnlyList<InventoryProject>? TestInventory { get; init; }

    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>
    /// Changed symbols from which no test can be reached (#70). Advisory: nothing here changes what
    /// runs. Selective runs only - a full run traverses nothing, so it checks nothing.
    /// </summary>
    public IReadOnlyList<UntestedChange> UntestedChanges { get; init; } = [];

    /// <summary>
    /// Changed symbols that were not checked, because checking stopped at
    /// <c>UntestedChanges.MaxTraversals</c>. Not counted as tested: unchecked is not covered.
    /// </summary>
    public int UncheckedChanges { get; init; }

    public PhaseTimings Timings { get; init; } = new();

    public double ElapsedSeconds { get; init; }

    public bool IsFullRun => Mode == "full";

    /// <summary>
    /// True when nothing in this report can be relied on. Not a synonym for <see cref="IsFullRun"/>:
    /// a full run is a decision, this is a failed load wearing a decision's clothes.
    /// </summary>
    [JsonIgnore]
    public bool WorkspaceUnusable => LoadFailures.Count > 0;

    public double SelectionRatio => TotalTests == 0 ? 0 : (double)SelectedTests / TotalTests;

    public double ImpactRatio => TotalTests == 0 ? 0 : (double)ImpactedTests / TotalTests;

    /// <summary>
    /// How long the full suite has to take before selecting is worth it, in seconds, or null when
    /// it never is.
    /// </summary>
    /// <remarks>
    /// Analysis is not free, and a tool that hides its own cost is exactly the kind that gets
    /// abandoned after someone measures it. With analysis cost <c>A</c>, full suite time <c>T</c>
    /// and selected fraction <c>f</c>, running selectively takes <c>A + fT</c>, which beats
    /// <c>T</c> only when <c>T > A / (1 - f)</c>. That number is worth printing: it converts a
    /// selection ratio into the one question an adopter actually has.
    /// </remarks>
    public double? BreakEvenSuiteSeconds =>
        SelectionRatio >= 1 || ElapsedSeconds <= 0 ? null : ElapsedSeconds / (1 - SelectionRatio);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>A report as <see cref="ToJson"/> wrote it. Null when the document is not one.</summary>
    /// <exception cref="JsonException">Not JSON, or not this shape.</exception>
    public static AnalysisReport? FromJson(string json) => JsonSerializer.Deserialize<AnalysisReport>(json, JsonOptions);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}
