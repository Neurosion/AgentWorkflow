using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Improve;

// The host the command opens, and `aw improve` over the shipped sample workflows with the shipped sample settings
// (samples/improve.env.example): a real file store, the real engine, no fakes.
public sealed class ImproveHostAndSampleTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");
    private static readonly string EnvExample = Path.Combine(Samples, "improve.env.example");

    private readonly string _root = Directory.CreateTempSubdirectory("aw-improve-sample").FullName;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IHostFactory Host(string workflowFile, Dictionary<string, string?>? extra = null) => new(workflowFile, _root, extra);

    private sealed class IHostFactory(string workflowFile, string root, Dictionary<string, string?>? extra)
    {
        public Outcome<ImproveSession> Open(string[] args) =>
            ImproveHost.Open(
                () =>
                {
                    var builder = ImproveHost.CreateBuilder([.. args, "--env-file", EnvExample]);
                    var settings = new Dictionary<string, string?>
                    {
                        [$"Workflows:{Path.GetFileNameWithoutExtension(workflowFile).Split('.')[0]}:Path"] = Path.Combine(Samples, workflowFile),
                        ["Store:Kind"] = "file",
                        ["Store:File:Root"] = root,
                    };
                    foreach (var (key, value) in extra ?? []) settings[key] = value;
                    builder.Configuration.AddInMemoryCollection(settings);
                    return builder.Build();
                },
                (_, _) => Task.CompletedTask);
    }

    private async Task SeedAsync(string anchor)
    {
        var store = new FileStateStore(_root);
        await store.Seed(new ItemSnapshot(anchor, "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "improvements", ["title"] = "Process improvements" }, 0), Ct);
        foreach (var n in Enumerable.Range(1, 3))
        {
            var fields = new Dictionary<string, object?>
            {
                [HierarchyFields.Type] = "flag",
                [HierarchyFields.Parent] = anchor,
                ["title"] = $"flag {n}",
                ["signature"] = " Build-Failure | Dev | Missing Tool ",
            };
            await store.Seed(new ItemSnapshot($"{anchor}.F{n}", "open", fields, 0), Ct);
        }
    }

    [Fact]
    public void Open_binds_the_improve_settings_and_acts_as_a_role_of_the_workflow()
    {
        using var session = Host("default.workflow.yaml").Open([]).Value!;

        session.Options.Role.ShouldBe("human");
        session.Options.Intake.Anchor.ChildrenProperty.ShouldBe("items");
        session.Options.Intake.BaselineMetric.ShouldBe("flag-recurrence");
    }

    [Fact]
    public void Open_refuses_a_role_the_workflow_does_not_have()
    {
        var opened = Host("default.workflow.yaml", new() { ["Improve:Role"] = "nobody" }).Open([]);

        opened.IsOk.ShouldBeFalse();
        opened.Violation!.Target.ShouldBe("Improve:Role");
        ImproveOptions.IsConfig(opened.Violation).ShouldBeTrue();
    }

    [Fact]
    public void Open_refuses_a_misspelt_improve_setting()
    {
        var opened = Host("default.workflow.yaml", new() { ["Improve:Intake:FlagTyp"] = "flag" }).Open([]);

        opened.IsOk.ShouldBeFalse();
        opened.Violation!.Target.ShouldBe("Improve:Intake:FlagTyp");
    }

    [Theory]
    [InlineData("default.workflow.yaml", "change", "IMPR-001")]
    [InlineData("agentworkflow.workflow.yaml", "spike", "PROJ-IMPR-001")]
    public async Task The_sample_workflow_and_settings_run_intake_detect_and_verify_end_to_end(string workflowFile, string thirdDetectType, string anchor)
    {
        await SeedAsync(anchor);
        var host = Host(workflowFile, new() { ["Improve:Detect:Types:2"] = thirdDetectType, ["Improve:Intake:Anchor:Item"] = anchor, ["Commands:Path"] = Path.Combine(Samples, "commands.yaml") });

        var first = await ImproveCommand.RunAsync(["improve", "intake", "--format", "json"], host.Open, TimeProvider.System, _out, _err, Ct);

        first.ShouldBe((int)ImproveExit.Ok, _err.ToString());
        using var report = JsonDocument.Parse(_out.ToString());
        var filed = report.RootElement.GetProperty("filed").EnumerateArray().Single();
        filed.GetProperty("signature").GetString().ShouldBe("build-failure|dev|missing tool");
        var improvement = filed.GetProperty("created")[0].GetString()!;
        var store = new FileStateStore(_root);
        var stored = (await store.Get(improvement, Ct))!;
        stored.Fields[HierarchyFields.Type].ShouldBe("improvement");
        stored.Fields[HierarchyFields.Parent].ShouldBe(anchor);
        stored.State.ShouldBe("backlog");
        foreach (var n in Enumerable.Range(1, 3)) (await store.Get($"{anchor}.F{n}", Ct))!.State.ShouldBe("resolved");

        _out.GetStringBuilder().Clear();
        var second = await ImproveCommand.RunAsync(["improve", "intake", "--format", "json"], host.Open, TimeProvider.System, _out, _err, Ct);
        second.ShouldBe((int)ImproveExit.Ok, _err.ToString());
        using var again = JsonDocument.Parse(_out.ToString());
        again.RootElement.GetProperty("filed").GetArrayLength().ShouldBe(0);

        var detect = await ImproveCommand.RunAsync(["improve", "detect"], host.Open, TimeProvider.System, _out, _err, Ct);
        detect.ShouldBe((int)ImproveExit.Ok, _err.ToString());

        // Not applied yet, so the observation window cannot have started.
        var verify = await ImproveCommand.RunAsync(["improve", "verify", "--item", improvement], host.Open, TimeProvider.System, _out, _err, Ct);
        verify.ShouldBe((int)ImproveExit.NotReady, _err.ToString());
    }
}
