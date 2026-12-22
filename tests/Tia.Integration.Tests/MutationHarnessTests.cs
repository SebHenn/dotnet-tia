using Tia.Core.Infrastructure;
using Tia.Core.Model;
using Tia.Core.Reporting;
using Tia.Workspace.Harness;

namespace Tia.Integration.Tests;

/// <summary>
/// The gate's own logic.
/// </summary>
/// <remarks>
/// Every correctness claim this project makes rests on the mutation harness, and until now the
/// harness itself had no tests at all. A gate that is wrong does not fail loudly - it reports PASS,
/// which is indistinguishable from working and makes every number derived from it worthless.
/// </remarks>
public sealed class MutationHarnessTests
{
    private static readonly HashSet<string> Selected = new(StringComparer.Ordinal)
    {
        "App.Tests.CounterTests.Increments",
        "App.Tests.WidgetTests.Cases",
    };

    [Fact]
    public void A_failing_test_in_the_selection_is_not_a_miss()
    {
        Assert.True(MutationHarness.IsSelected("App.Tests.CounterTests.Increments", Selected));
    }

    private static ProjectSelection Project(string name, TestRunner runner) => new()
    {
        Name = name,
        ProjectPath = name + ".csproj",
        Framework = nameof(TestFramework.XUnitV3),
        Runner = runner.ToString(),
        TotalTests = 1,
        SelectedTests = 1,
        Filtered = false,
    };

    /// <summary>
    /// A project with no TRX writer can never produce a usable sample, so the harness refuses the
    /// run up front rather than spending N samples to say "inconclusive" N times. The refusal has
    /// to name the package, and the package depends on the runner - telling a Microsoft.Testing
    /// .Platform project to add Microsoft.NET.Test.Sdk is advice that does not work.
    /// </summary>
    [Fact]
    public void The_preflight_names_the_right_package_per_runner()
    {
        var message = MutationHarness.UnobservableMessage(
            ["Mtp.Tests", "VsTest.Tests"],
            [
                Project("Mtp.Tests", TestRunner.MicrosoftTestingPlatform),
                Project("VsTest.Tests", TestRunner.VsTest),
            ]);

        Assert.Contains("Mtp.Tests: add Microsoft.Testing.Extensions.TrxReport", message, StringComparison.Ordinal);
        Assert.Contains("VsTest.Tests: add Microsoft.NET.Test.Sdk", message, StringComparison.Ordinal);
    }

    private static MutationSample CleanSample(int index) => new()
    {
        Index = index,
        Outcome = SampleOutcome.Clean,
    };

    /// <summary>
    /// The property the whole opt-in rests on. A project-granularity run reads exit codes, so it
    /// sees that a project failed and not which of its tests did - "no miss found" is therefore not
    /// "no miss exists". If this ever reports a pass, the weaker gate has silently become
    /// indistinguishable from the real one, which is the failure the gate exists to prevent.
    /// </summary>
    [Fact]
    public void A_project_granularity_run_never_passes_however_clean_it_is()
    {
        var clean = new MutationHarnessResult([CleanSample(1), CleanSample(2)], ProjectGranularity: true);

        Assert.Equal(0, clean.Misses);
        Assert.Equal(2, clean.Usable);
        Assert.True(clean.FoundNoMiss);
        Assert.False(clean.Passed);
    }

    /// <summary>
    /// The same run at full granularity does pass, so the difference above is the granularity and
    /// not something incidental about how the samples were built.
    /// </summary>
    [Fact]
    public void The_same_samples_read_per_test_do_pass()
    {
        Assert.True(new MutationHarnessResult([CleanSample(1), CleanSample(2)]).Passed);
    }

    /// <summary>
    /// A miss found at project granularity is still a miss. The weaker gate is worth having only
    /// because it can fail, and a run that could never fail would be theatre.
    /// </summary>
    [Fact]
    public void A_project_granularity_run_still_reports_a_miss()
    {
        var missed = new MutationHarnessResult(
            [new MutationSample { Index = 1, Outcome = SampleOutcome.Miss, Misses = ["Api.Tests (whole project)"] }],
            ProjectGranularity: true);

        Assert.Equal(1, missed.Misses);
        Assert.False(missed.FoundNoMiss);
        Assert.False(missed.Passed);
    }

    /// <summary>
    /// An unobservable project the survey never listed still has to be named. Falling back to the
    /// VSTest package is a guess, but a silent omission would leave the reader with a refusal that
    /// does not say which project caused it.
    /// </summary>
    [Fact]
    public void The_preflight_still_names_a_project_it_has_no_runner_for()
    {
        var message = MutationHarness.UnobservableMessage(["Ghost.Tests"], []);

        Assert.Contains("Ghost.Tests", message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The gate's one defect is a test the selection left out, so a repeat run may only clear a
    /// candidate it actually watched pass: the heap-limit test failed once and passed again (#256),
    /// and that is a flake, not a miss.
    /// </summary>
    [Fact]
    public void A_candidate_that_passes_when_the_mutation_is_run_again_is_cleared_and_named()
    {
        var repeat = new SuiteRun(
            [("App.Tests", "App.Tests.CounterTests.Decrements")], [], ["App.Tests"], [], []);

        var (confirmed, unconfirmed) = MutationHarness.ConfirmMisses(
            [("App.Tests", "App.Tests.CounterTests.Decrements"), ("App.Tests", "App.Tests.HeapTests.Allocates")],
            repeat);

        Assert.Equal(["App.Tests.CounterTests.Decrements"], confirmed.Select(c => c.Test));
        Assert.Equal(["App.Tests.HeapTests.Allocates"], unconfirmed);
    }

    /// <summary>
    /// A repeat that could not read the project says nothing about the candidate, and an unproven
    /// clearance is how a gate starts missing misses.
    /// </summary>
    [Fact]
    public void A_candidate_stays_a_miss_when_the_repeat_could_not_observe_its_project()
    {
        var repeat = new SuiteRun([], ["App.Tests"], [], ["App.Tests"], []);

        var (confirmed, unconfirmed) = MutationHarness.ConfirmMisses(
            [("App.Tests", "App.Tests.CounterTests.Decrements")], repeat);

        Assert.Single(confirmed);
        Assert.Empty(unconfirmed);
    }

    [Fact]
    public void A_failing_test_outside_the_selection_is_a_miss()
    {
        Assert.False(MutationHarness.IsSelected("App.Tests.CounterTests.Decrements", Selected));
    }

    [Fact]
    public void A_same_named_test_in_a_different_class_is_a_miss()
    {
        // The defect this test exists for. The comparison was a symmetric suffix match, so a
        // failing Other.CounterTests.Increments matched the selected App.Tests.CounterTests
        // .Increments and the sample was recorded Clean - a miss reported as a pass.
        Assert.False(MutationHarness.IsSelected("Other.CounterTests.Increments", Selected));
    }

    [Fact]
    public void A_test_whose_name_merely_ends_with_a_selected_name_is_a_miss()
    {
        Assert.False(MutationHarness.IsSelected("Prefixed.App.Tests.CounterTests.Increments", Selected));
    }

    [Fact]
    public void A_data_case_matches_the_method_it_belongs_to()
    {
        // Parameterised tests are selected whole, so the selection names the method while the
        // runner reports each case.
        Assert.True(MutationHarness.IsSelected("""App.Tests.WidgetTests.Cases(1, "a")""", Selected));
    }

    [Fact]
    public void A_data_case_of_an_unselected_method_is_still_a_miss()
    {
        Assert.False(MutationHarness.IsSelected("App.Tests.WidgetTests.Other(1)", Selected));
    }

    [Fact]
    public void A_run_that_observed_nothing_does_not_pass()
    {
        // "Zero misses" out of zero observations is not a pass. A run where every sample was
        // skipped must not look like a run that saw everything and found nothing wrong - that is
        // how a gate silently stops gating.
        var result = new MutationHarnessResult([Skipped(1), Skipped(2)]);

        Assert.Equal(0, result.Usable);
        Assert.Equal(0, result.Misses);
        Assert.False(result.Passed);
    }

    [Fact]
    public void A_run_with_usable_samples_and_no_misses_passes()
    {
        var result = new MutationHarnessResult([Clean(1), Skipped(2), Clean(3)]);

        Assert.Equal(2, result.Usable);
        Assert.Equal(1, result.Skipped);
        Assert.True(result.Passed);
    }

    [Fact]
    public void A_single_miss_fails_the_run()
    {
        var result = new MutationHarnessResult([Clean(1), Missed(2, "App.Tests.WidgetTests.Works")]);

        Assert.Equal(1, result.Misses);
        Assert.False(result.Passed);
    }

    /// <summary>
    /// Issue #21. A clean sample with no failing test is right about selection and says nothing
    /// about it - selection cannot miss a failure that does not exist - but it is the one thing
    /// only this harness knows about the suite: nothing in it noticed the change.
    /// </summary>
    [Fact]
    public void A_usable_sample_that_broke_no_test_is_unobserved_and_still_passes()
    {
        var result = new MutationHarnessResult(
        [
            Clean(1),
            new MutationSample { Index = 2, Outcome = SampleOutcome.Clean, FailingTests = 3 },
            Skipped(3),
            TimedOut(4),
            Clean(5),
        ]);

        Assert.Equal([1, 5], result.Unobserved.Select(s => s.Index));
        Assert.True(result.Passed);
    }

    [Fact]
    public void A_missed_sample_is_never_counted_as_unobserved()
    {
        var result = new MutationHarnessResult([Missed(1, "App.Tests.WidgetTests.Works")]);

        Assert.Empty(result.Unobserved);
    }

    [Fact]
    public void A_sample_that_does_not_restore_a_file_is_detected()
    {
        // The guard added after a real incident: the harness stripped a byte-order mark on read
        // and never wrote it back, so every later sample analysed that leftover change too. The
        // diff grew with each sample, the selection grew with it, and a gate that selects more and
        // more cannot find a miss - while still printing PASS.
        var directory = Directory.CreateTempSubdirectory("tia-drift-");

        try
        {
            var file = Path.Combine(directory.FullName, "Widget.cs");
            File.WriteAllText(file, "class Widget { }");
            var before = MutationHarness.Fingerprint([file]);

            Assert.Null(MutationHarness.Drift([file], before));

            // A single byte, the shape the real defect took.
            File.WriteAllText(file, "﻿class Widget { }");
            Assert.Equal(file, MutationHarness.Drift([file], before));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_harness_refuses_to_start_against_a_working_tree_that_is_not_clean()
    {
        // Same failure as the drift guard above, arriving from the other direction: the drift check
        // catches a change the harness made and did not undo, this catches one that was already
        // there. Both end as a selection that grows sample by sample until no miss can be detected,
        // and both print PASS while doing it. The replay harness has refused a dirty tree since it
        // was written; the mutation harness mutates files in place and did not.
        var directory = Directory.CreateTempSubdirectory("tia-clean-");

        try
        {
            var root = directory.FullName;
            var token = TestContext.Current.CancellationToken;

            Git(root, token, "init", "--initial-branch=main");
            Git(root, token, "config", "user.email", "tia@example.invalid");
            Git(root, token, "config", "user.name", "tia tests");

            File.WriteAllText(Path.Combine(root, "Widget.cs"), "class Widget { }");
            Git(root, token, "add", "-A");
            Git(root, token, "commit", "-m", "widget");

            // Committed: nothing for a sample's diff to pick up but its own mutation.
            MutationHarness.RequireCleanWorkingTree(root);

            File.WriteAllText(Path.Combine(root, "Widget.cs"), "class Widget { int x; }");

            var modified = Assert.Throws<InvalidOperationException>(
                () => MutationHarness.RequireCleanWorkingTree(root));
            Assert.Contains("Widget.cs", modified.Message, StringComparison.Ordinal);

            Git(root, token, "checkout", "--", "Widget.cs");
            MutationHarness.RequireCleanWorkingTree(root);

            // Untracked counts too, unlike the replay harness: DiffResolver deliberately adds
            // untracked files to the diff, so one inflates a sample exactly as a modified file does.
            File.WriteAllText(Path.Combine(root, "Extra.cs"), "class Extra { }");

            var untracked = Assert.Throws<InvalidOperationException>(
                () => MutationHarness.RequireCleanWorkingTree(root));
            Assert.Contains("Extra.cs", untracked.Message, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(directory.FullName, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }

            directory.Delete(recursive: true);
        }
    }

    private static void Git(string root, CancellationToken cancellationToken, params string[] args) =>
        ProcessRunner.Run("git", args, root, cancellationToken: cancellationToken);

    [Fact]
    public void A_deleted_file_counts_as_drift()
    {
        var directory = Directory.CreateTempSubdirectory("tia-drift-");

        try
        {
            var file = Path.Combine(directory.FullName, "Widget.cs");
            File.WriteAllText(file, "class Widget { }");
            var before = MutationHarness.Fingerprint([file]);

            File.Delete(file);
            Assert.Equal(file, MutationHarness.Drift([file], before));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The budget one mutated project gets, from the whole baseline suite's own duration.
    /// </summary>
    /// <remarks>
    /// Derived rather than configured because the only honest constant is a multiple - and it has
    /// to be bounded at both ends, because the baseline measures the whole suite while the budget
    /// applies per project. Four times a two-second suite would kill a project that merely had to
    /// restore; four times a two-hour suite is not a bound on anything.
    /// </remarks>
    [Theory]
    [InlineData(1, 120)]        // floor: a fast suite still gets two minutes
    [InlineData(30, 120)]       // still the floor - 4x is under it
    [InlineData(60, 240)]       // the multiple, once it clears the floor
    [InlineData(600, 1800)]     // ceiling: a ten-minute suite is capped at thirty
    [InlineData(7200, 1800)]    // a hang is a hang whatever the multiple says
    public void The_budget_scales_with_the_baseline_and_is_bounded_at_both_ends(int baselineSeconds, int expectedSeconds) =>
        Assert.Equal(
            TimeSpan.FromSeconds(expectedSeconds),
            MutationHarness.Budget(TimeSpan.FromSeconds(baselineSeconds)));

    /// <summary>
    /// A sample whose suite was killed proves nothing about the selection, so it cannot count
    /// toward the number that decides whether the run proved anything at all.
    /// </summary>
    [Fact]
    public void A_timed_out_sample_is_not_usable()
    {
        var result = new MutationHarnessResult([Clean(1), TimedOut(2)]);

        Assert.Equal(1, result.Usable);
        Assert.Equal(1, result.TimedOut);
        Assert.Equal(0, result.Skipped);
    }

    /// <summary>
    /// The whole point of the outcome existing. Every sample hanging means the harness learned
    /// nothing, and a run that learned nothing must not read as a run that found nothing wrong.
    /// </summary>
    [Fact]
    public void A_run_of_nothing_but_timeouts_does_not_pass()
    {
        var result = new MutationHarnessResult([TimedOut(1), TimedOut(2)]);

        Assert.Equal(0, result.Usable);
        Assert.False(result.Passed);
        Assert.False(result.FoundNoMiss);
    }

    private static MutationSample Clean(int index) => new() { Index = index, Outcome = SampleOutcome.Clean };

    private static MutationSample TimedOut(int index) => new()
    {
        Index = index,
        Outcome = SampleOutcome.TimedOut,
        SkipReason = "App.Tests ran past 120s and was killed",
    };

    private static MutationSample Skipped(int index) => new()
    {
        Index = index,
        Outcome = SampleOutcome.Skipped,
        SkipReason = "no mutation site",
    };

    private static MutationSample Missed(int index, params string[] misses) => new()
    {
        Index = index,
        Outcome = SampleOutcome.Miss,
        Misses = misses,
    };

    [Fact]
    public void The_first_failure_is_found_at_its_position_in_the_run_order()
    {
        // One-based, because it answers "how many tests in", not "how many before".
        IReadOnlyList<string> ordered = ["App.Tests.A.One", "App.Tests.B.Two", "App.Tests.C.Three"];

        Assert.Equal(2, MutationHarness.FirstFailureAt(ordered, [("App.Tests", "App.Tests.B.Two")]));
    }

    [Fact]
    public void The_earliest_failure_wins_when_several_fail()
    {
        // The ordered run surfaces whichever comes first, whatever order the runner reported them.
        IReadOnlyList<string> ordered = ["App.Tests.A.One", "App.Tests.B.Two", "App.Tests.C.Three"];

        var at = MutationHarness.FirstFailureAt(
            ordered, [("App.Tests", "App.Tests.C.Three"), ("App.Tests", "App.Tests.A.One")]);

        Assert.Equal(1, at);
    }

    [Fact]
    public void A_parameterised_failure_is_found_by_its_selected_name()
    {
        // A parameterised test is selected whole, so the runner's name carries arguments the
        // selection never had. Matching them naively would report "no position" for a failure that
        // very much has one, and quietly drop the sample out of the average.
        IReadOnlyList<string> ordered = ["App.Tests.A.One", "App.Tests.WidgetTests.Cases"];

        var at = MutationHarness.FirstFailureAt(
            ordered, [("App.Tests", """App.Tests.WidgetTests.Cases(1, "a")""")]);

        Assert.Equal(2, at);
    }

    [Fact]
    public void A_failure_outside_the_order_has_no_position()
    {
        // That is a miss, counted as one elsewhere. Reporting it as position zero rather than as
        // some position keeps it out of the ordering average, where it would otherwise look like
        // an excellent result: the earliest possible failure, in a run that never found it.
        IReadOnlyList<string> ordered = ["App.Tests.A.One"];

        Assert.Equal(0, MutationHarness.FirstFailureAt(ordered, [("App.Tests", "App.Tests.Z.Missed")]));
    }

    [Fact]
    public void A_green_sample_has_no_position_either()
    {
        Assert.Equal(0, MutationHarness.FirstFailureAt(["App.Tests.A.One"], []));
    }

    [Fact]
    public void Only_samples_with_a_located_failure_reach_the_ordering_average()
    {
        var result = new MutationHarnessResult(
        [
            new MutationSample { Index = 1, Outcome = SampleOutcome.Clean, FirstFailurePosition = 1, OrderedTests = 10 },
            new MutationSample { Index = 2, Outcome = SampleOutcome.Clean, FirstFailurePosition = 9, OrderedTests = 10 },
            // Green: nothing failed, so it says nothing about the order.
            new MutationSample { Index = 3, Outcome = SampleOutcome.Clean, FirstFailurePosition = 0, OrderedTests = 10 },
        ]);

        var ttff = Assert.NotNull(result.TimeToFirstFailure);

        Assert.Equal(2, ttff.Samples);
        Assert.Equal(0.5, ttff.Ordered, 3);
        Assert.Equal(0.55, ttff.Unordered, 3);
    }

    [Fact]
    public void An_ordering_average_over_nothing_is_not_reported()
    {
        // Zero samples would average to zero, which reads as "the first failure was always first".
        var result = new MutationHarnessResult([new MutationSample { Index = 1, Outcome = SampleOutcome.Skipped }]);

        Assert.Null(result.TimeToFirstFailure);
    }
}
