using Shouldly;
using YamlDotNet.Serialization;

namespace AgentWorkflow.Tests.Architecture;

/// <summary>
/// A push to <c>staging</c> that promotes to <c>main</c> must version exactly like <c>main</c>: the promoted commit gets <c>v0.1.N</c> with no branch label.
/// </summary>
public sealed class GitVersionConfigTests
{
    private static Dictionary<object, object> Branch(string name)
    {
        var text = File.ReadAllText(Path.Combine(SourceTree.Root, "gitversion.yml"));
        var config = new Deserializer().Deserialize<Dictionary<object, object>>(text);
        var branches = (Dictionary<object, object>)config["branches"];
        branches.ShouldContainKey(name);
        return (Dictionary<object, object>)branches[name];
    }

    [Fact]
    public void Staging_branch_is_versioned_as_a_labelless_continuous_deployment_patch_branch_off_main()
    {
        var staging = Branch("staging");

        staging["regex"].ShouldBe("^staging$");
        staging["label"].ShouldBe("");
        staging["mode"].ShouldBe("ContinuousDeployment");
        staging["increment"].ShouldBe("Patch");
        ((List<object>)staging["source-branches"]).ShouldBe(["main"]);
    }

    [Fact]
    public void Staging_matches_main_on_mode_label_and_increment()
    {
        var main = Branch("main");
        var staging = Branch("staging");

        foreach (var key in new[] { "mode", "label", "increment" })
        {
            staging.GetValueOrDefault(key).ShouldBe(main.GetValueOrDefault(key), $"staging differs from main on '{key}'.");
        }
    }
}
