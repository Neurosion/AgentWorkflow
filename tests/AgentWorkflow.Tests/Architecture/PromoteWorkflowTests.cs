using Shouldly;
using YamlDotNet.Serialization;

namespace AgentWorkflow.Tests.Architecture;

// The promote half of ci.yml: a push to staging, once every build-and-test leg is green, fast-forwards main with PROMOTE_TOKEN and publishes in that run.
public sealed class PromoteWorkflowTests
{
    private const string Token = "PROMOTE_TOKEN";

    private static Dictionary<object, object> Workflow(string text) => new Deserializer().Deserialize<Dictionary<object, object>>(text);

    private static Dictionary<object, object> Ci => Workflow(RuntimeIdentifiersTests.Ci);

    private static Dictionary<object, object> Map(Dictionary<object, object> from, string key) => (Dictionary<object, object>)from[key];

    private static Dictionary<object, object> Job(string name) => Map(Map(Ci, "jobs"), name);

    private static List<Dictionary<object, object>> Steps(string job) =>
        [.. ((List<object>)Job(job)["steps"]).Cast<Dictionary<object, object>>()];

    private static string? Text(Dictionary<object, object> step, string key) => step.GetValueOrDefault(key) as string;

    private static List<string> Branches(string trigger) =>
        [.. ((List<object>)Map(Map(Ci, "on"), trigger)["branches"]).Cast<string>()];

    private static IEnumerable<(string File, Dictionary<object, object> Workflow)> AllWorkflows() =>
        Directory.EnumerateFiles(Path.Combine(SourceTree.Root, ".github", "workflows"), "*.y*ml")
            .Select(f => (f, Workflow(File.ReadAllText(f))));

    // c-1
    [Fact]
    public void Ci_runs_on_a_push_to_staging_and_pull_requests_into_main_and_by_hand()
    {
        var on = Map(Ci, "on");

        on.Keys.Cast<string>().ShouldBe(["push", "pull_request", "workflow_dispatch"], ignoreOrder: true);
        Branches("push").ShouldBe(["staging"]);
        Branches("pull_request").ShouldBe(["main"]);
    }

    // c-2
    [Fact]
    public void The_promote_job_follows_build_and_test_on_a_staging_push_with_read_only_permissions_and_runs_the_script()
    {
        var promote = Job("promote");

        promote["needs"].ShouldBe("build-and-test");
        promote["if"].ShouldBe("github.event_name != 'pull_request' && github.ref == 'refs/heads/staging'");
        Map(promote, "permissions").ToDictionary(p => (string)p.Key, p => (string)p.Value).ShouldBe(new Dictionary<string, string> { ["contents"] = "read" });
        var run = Steps("promote").Single(s => Text(s, "id") == "promote");
        Text(run, "run")!.ShouldContain("./scripts/promote-main.ps1 -Sha");
        Text(run, "run")!.ShouldContain("$env:GITHUB_SHA");
        Text(run, "shell").ShouldBe("pwsh");
    }

    // c-3
    [Fact]
    public void The_promote_job_exposes_what_the_script_wrote_as_job_outputs()
    {
        var outputs = Map(Job("promote"), "outputs").ToDictionary(p => (string)p.Key, p => (string)p.Value);

        outputs.ShouldBe(new Dictionary<string, string>
        {
            ["promoted"] = "${{ steps.promote.outputs.promoted }}",
            ["publish"] = "${{ steps.promote.outputs.publish }}",
        });
    }

    // c-4
    [Theory]
    [InlineData("release")]
    [InlineData("pages")]
    public void Release_and_pages_run_after_promote_only_when_it_says_publish(string job)
    {
        var jobDefinition = Job(job);

        jobDefinition["needs"].ShouldBe("promote");
        jobDefinition["if"].ShouldBe("needs.promote.outputs.publish == 'true'");
    }

    // c-5
    [Fact]
    public void No_workflow_file_triggers_on_a_push_to_main()
    {
        var workflows = AllWorkflows().ToList();

        workflows.ShouldNotBeEmpty();
        foreach (var (file, workflow) in workflows)
        {
            var on = workflow["on"];
            var push = on is Dictionary<object, object> triggers ? triggers.GetValueOrDefault("push") : null;
            on.ShouldNotBe("push", file);
            if (push is Dictionary<object, object> pushed && pushed.GetValueOrDefault("branches") is List<object> branches)
            {
                branches.Cast<string>().ShouldNotContain("main", file);
            }
            else
            {
                push.ShouldBeNull($"{file}: a push trigger without a branch list also fires for main.");
            }
        }
    }

    // c-6
    [Fact]
    public void The_release_job_keeps_the_built_in_token_and_the_release_target_sha()
    {
        var release = Steps("release").Single(s => Text(s, "name") == "GitHub Release");

        Map(release, "env")["GH_TOKEN"].ShouldBe("${{ github.token }}");
        Text(release, "run")!.ShouldContain("--target \"$GITHUB_SHA\"");
        Map(Job("release"), "permissions")["contents"].ShouldBe("write");
        Steps("release").ShouldContain(s => Text(s, "name") == "Refuse a re-run overtaken by a later release");
    }

    // c-7
    [Fact]
    public void One_red_build_leg_skips_promote_release_and_pages()
    {
        foreach (var job in new[] { "promote", "release", "pages" })
        {
            var condition = (string)Job(job)["if"];
            foreach (var override_ in new[] { "always()", "!cancelled()", "failure()" })
            {
                condition.ShouldNotContain(override_, customMessage: job);
            }
        }

        var strategy = Map(Job("build-and-test"), "strategy");
        strategy["fail-fast"].ShouldBe("false");
        ((List<object>)Map(strategy, "matrix")["os"]).Cast<string>().ShouldBe(["ubuntu-latest", "windows-latest", "macos-latest"]);
    }

    // c-8
    [Fact]
    public void Runs_of_one_ref_queue_and_only_pull_request_runs_are_cancelled()
    {
        var concurrency = Map(Ci, "concurrency");

        concurrency["group"].ShouldBe("${{ github.workflow }}-${{ github.ref }}");
        concurrency["cancel-in-progress"].ShouldBe("${{ github.event_name == 'pull_request' }}");
    }

    // c-9
    [Fact]
    public void The_first_promote_step_fails_with_a_message_when_the_token_secret_is_missing_before_checkout()
    {
        var steps = Steps("promote");
        var first = steps[0];

        Map(first, "env")[Token].ShouldBe("${{ secrets.PROMOTE_TOKEN }}");
        Text(first, "run")!.ShouldContain("PROMOTE_TOKEN secret is not set. Create it: docs/releasing.md#promote-token. main unchanged.");
        Text(first, "run")!.ShouldContain("exit 1");
        steps.FindIndex(s => Text(s, "id") == "checkout").ShouldBeGreaterThan(0);
    }

    // c-10
    [Fact]
    public void Checkout_uses_the_promote_token_and_a_rejected_token_gets_its_own_message()
    {
        var steps = Steps("promote");
        var checkout = steps.FindIndex(s => Text(s, "id") == "checkout");
        var with = Map(steps[checkout], "with");

        Text(steps[checkout], "uses")!.ShouldStartWith("actions/checkout@");
        with["fetch-depth"].ShouldBe("0");
        with["token"].ShouldBe("${{ secrets.PROMOTE_TOKEN }}");
        var explain = steps[checkout + 1];
        explain["if"].ShouldBe("failure() && steps.checkout.outcome == 'failure'");
        Text(explain, "run")!.ShouldContain("PROMOTE_TOKEN was rejected (expired, revoked or no access to this repo). Renew it: docs/releasing.md#promote-token. main unchanged.");
    }

    // c-11
    [Fact]
    public void The_promote_token_appears_in_the_promote_job_only()
    {
        var ci = Ci;
        var serializer = new SerializerBuilder().Build();
        var jobs = Map(ci, "jobs");

        serializer.Serialize(jobs["promote"]).ShouldContain(Token);
        foreach (var name in jobs.Keys.Cast<string>().Where(n => n != "promote"))
        {
            serializer.Serialize(jobs[name]).ShouldNotContain(Token, customMessage: name);
        }

        ci.Keys.Cast<string>().Where(k => k != "jobs").ShouldAllBe(k => !serializer.Serialize(ci[k]).Contains(Token));
        foreach (var (file, workflow) in AllWorkflows().Where(w => Path.GetFileName(w.File) != "ci.yml"))
        {
            serializer.Serialize(workflow).ShouldNotContain(Token, customMessage: file);
        }
    }

    // c-12
    [Fact]
    public void After_checkout_stores_the_token_only_the_explain_step_and_the_script_run()
    {
        var steps = Steps("promote");
        var checkout = steps.FindIndex(s => Text(s, "id") == "checkout");
        var after = steps.Skip(checkout + 1).ToList();

        after.Count.ShouldBe(2);
        after.ShouldAllBe(s => !s.ContainsKey("uses"));
        after.ShouldContain(s => Text(s, "id") == "promote");
        after.ShouldAllBe(s => !(Text(s, "run") ?? "").Contains("upload", StringComparison.OrdinalIgnoreCase));
    }

    // c-13
    [Fact]
    public void No_workflow_runs_fork_code_with_secrets_and_promote_skips_pull_requests()
    {
        foreach (var (file, workflow) in AllWorkflows())
        {
            var triggers = workflow["on"] is Dictionary<object, object> map ? map.Keys.Cast<string>().ToList() : [(string)workflow["on"]];
            triggers.ShouldNotContain("pull_request_target", file);
            triggers.ShouldNotContain("workflow_run", file);
        }

        ((string)Job("promote")["if"]).ShouldContain("github.event_name != 'pull_request'");
        ((string)Job("promote")["if"]).ShouldContain("github.ref == 'refs/heads/staging'");
    }
}
