using System.Diagnostics;
using AgentWorkflow.Tests.Samples.WorkflowPages;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// One script run on the real samples; every assertion reads that output. Regenerate with scripts/build-workflow-pages.ps1.
[Collection(WorkflowPagesScriptCollection.Name)]
public sealed class WorkflowPagesDriftTests : IClassFixture<WorkflowPagesDriftTests.DriftRun>
{
    private readonly DriftRun _run;

    public WorkflowPagesDriftTests(DriftRun run) => _run = run;

    public sealed class DriftRun : IDisposable
    {
        private readonly PagesHarness _h = new();

        public PagesHarness.Result Result { get; }

        public string Pages => _h.Pages;

        public TimeSpan Elapsed { get; }

        public DriftRun()
        {
            var timer = Stopwatch.StartNew();
            Result = _h.Run(samples: Path.Combine(PagesHarness.RepoRoot, "samples"), viewer: Path.Combine(PagesHarness.RepoRoot, "viewer"));
            Elapsed = timer.Elapsed;
        }

        public void Dispose() => _h.Dispose();
    }

    [Fact]
    public void Every_real_sample_exports_and_diagrams()
    {
        TestContext.Current.SendDiagnosticMessage($"build-workflow-pages on real samples: {_run.Elapsed.TotalSeconds:F1} s");

        _run.Result.Exit.ShouldBe(0, _run.Result.Both);
    }

    [Fact]
    public void Committed_pages_equal_a_fresh_run_byte_for_byte()
    {
        _run.Result.Exit.ShouldBe(0, _run.Result.Both);

        var fresh = PagesHarness.Hashes(_run.Pages);
        var committed = PagesHarness.Hashes(Path.Combine(PagesHarness.RepoRoot, "docs", "workflows"));

        var missing = fresh.Keys.Except(committed.Keys).ToArray();
        var extra = committed.Keys.Except(fresh.Keys).ToArray();
        var differing = fresh.Keys.Intersect(committed.Keys).Where(k => fresh[k] != committed[k]).ToArray();
        var report = $"docs/workflows is stale; rerun scripts/build-workflow-pages.ps1. missing: [{string.Join(", ", missing)}] extra: [{string.Join(", ", extra)}] differing: [{string.Join(", ", differing)}]";
        (missing.Length + extra.Length + differing.Length).ShouldBe(0, report);
        committed.ShouldNotBeEmpty();
    }
}
