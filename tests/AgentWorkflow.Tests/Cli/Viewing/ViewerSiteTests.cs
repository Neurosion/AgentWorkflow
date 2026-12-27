using AgentWorkflow.Cli.Viewing;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Viewing;

public sealed class ViewerSiteTests
{
    // V16
    [Fact]
    public void Routes_answer_from_memory_after_their_source_is_gone()
    {
        var folder = Directory.CreateTempSubdirectory("agentworkflow-site-").FullName;
        var source = Path.Combine(folder, "workflow.json");
        File.WriteAllText(source, """{"workflow":{"id":"x"}}""");
        var site = ViewerSite.Create(File.ReadAllText(source));
        string[] paths = ["/", "/index.html", "/viewer.js", "/viewer.css", "/vendor/elk.bundled.js", "/workflow.json"];
        var before = paths.Select(p => site.Route("GET", p)).ToList();

        Directory.Delete(folder, recursive: true);
        var after = paths.Select(p => site.Route("GET", p)).ToList();

        after.ShouldAllBe(reply => reply.Status == 200 && reply.Body.Length > 0);
        after.Select(r => Convert.ToHexString(r.Body)).ShouldBe(before.Select(r => Convert.ToHexString(r.Body)));
    }
}
