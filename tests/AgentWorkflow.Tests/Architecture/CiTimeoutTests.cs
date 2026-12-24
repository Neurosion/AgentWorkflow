using System.Text.RegularExpressions;
using Shouldly;
using YamlDotNet.Serialization;

namespace AgentWorkflow.Tests.Architecture;

// The three nested limits of the build-and-test Test step: the test-run --timeout fires first, then the step, then the job.
public sealed class CiTimeoutTests
{
    private const string JobName = "build-and-test";
    private const string StepName = "Test";

    private static readonly Regex TestRunTimeout = new(@"--timeout\s+(\d+)m\b", RegexOptions.CultureInvariant);

    internal static string? OrderProblem(int testRunMinutes, int stepMinutes, int jobMinutes)
    {
        var ordered = testRunMinutes < stepMinutes && stepMinutes < jobMinutes;
        var problem = ordered
            ? null
            : $"test-run {testRunMinutes}m, step {stepMinutes}m, job {jobMinutes}m: each limit must be below the one enclosing it";
        return problem;
    }

    // Throws InvalidOperationException naming what is missing or ambiguous.
    internal static (int TestRun, int Step, int Job) Read(string ciYaml)
    {
        var workflow = new Deserializer().Deserialize<Dictionary<object, object>>(ciYaml);
        var jobs = workflow.GetValueOrDefault("jobs") as Dictionary<object, object>;
        var job = jobs?.GetValueOrDefault(JobName) as Dictionary<object, object>
            ?? throw new InvalidOperationException($"job '{JobName}' is missing");

        var steps = (job.GetValueOrDefault("steps") as List<object> ?? []).OfType<Dictionary<object, object>>();
        var step = steps.FirstOrDefault(s => s.GetValueOrDefault("name") as string == StepName)
            ?? throw new InvalidOperationException($"step '{StepName}' is missing in job '{JobName}'");

        var run = step.GetValueOrDefault("run") as string ?? "";
        var matches = TestRunTimeout.Matches(run);
        if (matches.Count == 0)
            throw new InvalidOperationException($"step '{StepName}' run has no '--timeout <n>m'");
        if (matches.Count > 1)
            throw new InvalidOperationException($"step '{StepName}' run has {matches.Count} '--timeout <n>m' tokens; ambiguous");

        var testRun = int.Parse(matches[0].Groups[1].Value);
        var stepMinutes = Minutes(step, $"step '{StepName}'");
        var jobMinutes = Minutes(job, $"job '{JobName}'");
        return (testRun, stepMinutes, jobMinutes);
    }

    private static int Minutes(Dictionary<object, object> owner, string what) =>
        owner.GetValueOrDefault("timeout-minutes") is string text && int.TryParse(text, out var minutes)
            ? minutes
            : throw new InvalidOperationException($"{what} has no 'timeout-minutes'");

    // TC1
    [Fact]
    public void The_real_ci_limits_are_25_35_45_in_order()
    {
        var (testRun, step, job) = Read(RuntimeIdentifiersTests.Ci);

        (testRun, step, job).ShouldBe((25, 35, 45));
        OrderProblem(testRun, step, job).ShouldBeNull();
    }

    // TC2
    [Theory]
    [InlineData(25, 35, 45)]
    [InlineData(1, 2, 3)]
    public void A_valid_order_has_no_problem(int testRun, int step, int job) =>
        OrderProblem(testRun, step, job).ShouldBeNull();

    // TC3, TC4
    [Theory]
    [InlineData(35, 35, 45)]
    [InlineData(40, 35, 45)]
    [InlineData(25, 45, 45)]
    [InlineData(25, 50, 45)]
    public void An_equal_or_inverted_pair_names_all_three_values(int testRun, int step, int job)
    {
        var problem = OrderProblem(testRun, step, job);

        problem.ShouldNotBeNull();
        problem.ShouldContain($"test-run {testRun}m");
        problem.ShouldContain($"step {step}m");
        problem.ShouldContain($"job {job}m");
    }

    private static string Ci(string? job = "timeout-minutes: 45", string? step = "timeout-minutes: 35", string run = "dotnet test --timeout 25m", string stepName = "Test", string jobName = JobName) =>
        $"jobs:\n  {jobName}:\n    {job}\n    steps:\n      - name: {stepName}\n        {step}\n        run: {run}\n";

    // TC10
    [Theory]
    [InlineData("other", "Test", "job 'build-and-test' is missing")]
    [InlineData("build-and-test", "Other", "step 'Test' is missing")]
    public void A_missing_job_or_step_fails_naming_it(string jobName, string stepName, string expected) =>
        Should.Throw<InvalidOperationException>(() => Read(Ci(jobName: jobName, stepName: stepName))).Message.ShouldContain(expected);

    // TC11
    [Theory]
    [InlineData("dotnet test")]
    [InlineData("dotnet test --timeout 1500s")]
    [InlineData("dotnet test --timeout 1h")]
    public void A_missing_or_non_minute_timeout_fails(string run) =>
        Should.Throw<InvalidOperationException>(() => Read(Ci(run: run))).Message.ShouldContain("--timeout <n>m");

    // TC12
    [Fact]
    public void A_missing_step_timeout_minutes_fails() =>
        Should.Throw<InvalidOperationException>(() => Read(Ci(step: "# none"))).Message.ShouldContain("step 'Test' has no 'timeout-minutes'");

    // TC12
    [Fact]
    public void A_missing_job_timeout_minutes_fails() =>
        Should.Throw<InvalidOperationException>(() => Read(Ci(job: "# none"))).Message.ShouldContain("job 'build-and-test' has no 'timeout-minutes'");

    // TC13
    [Fact]
    public void Two_timeout_tokens_fail_as_ambiguous() =>
        Should.Throw<InvalidOperationException>(() => Read(Ci(run: "dotnet test --timeout 25m --timeout 30m"))).Message.ShouldContain("ambiguous");
}
