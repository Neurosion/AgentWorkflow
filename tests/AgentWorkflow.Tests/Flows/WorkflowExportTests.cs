using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Architecture;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// The export model and its JSON writer over loaded definitions: what is in the document, in which order, in which bytes.
public sealed class WorkflowExportTests
{
    internal static readonly string Root = SourceTree.Root;
    internal static readonly string Fixtures = Path.Combine(Root, "tests", "fixtures", "workflow-export");

    internal static CombinedDefinition Load(string path)
    {
        var loaded = EngineWorld.Load(path, catalog: AgentWorkflow.Core.Tests.SampleRepo.Catalog());
        return loaded.IsOk ? loaded.Value! : throw new InvalidOperationException($"{path}: {loaded.Violation!.Message}");
    }

    internal static string Export(string path) =>
        WorkflowExportJson.Serialize(WorkflowExport.Of(Load(path), Path.GetFileName(path).Split('.')[0]));

    private static readonly string ExplainPath = Path.Combine(Fixtures, "explain.workflow.yaml");

    private static JsonElement Explain() => JsonDocument.Parse(Export(ExplainPath)).RootElement;

    private static JsonElement Named(JsonElement list, string name) => list.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);

    private static JsonElement Move(JsonElement doc, string type, string state, string trigger) =>
        Named(Named(doc.GetProperty("types"), type).GetProperty("states"), state).GetProperty("moves").EnumerateArray()
            .Single(m => m.GetProperty("trigger").GetString() == trigger);

    // TC-C1
    [Fact]
    public void The_kanban_sample_exports_to_the_golden_file()
    {
        var golden = File.ReadAllText(Path.Combine(Fixtures, "kanban.golden.json")).ReplaceLineEndings("\n");

        Export(Path.Combine(Root, "samples", "kanban.workflow.yaml")).ShouldBe(golden);
    }

    // TC-C3
    [Fact]
    public void Every_explanation_string_of_the_definition_is_exported_at_its_path()
    {
        var doc = Explain();

        doc.GetProperty("workflow").GetProperty("id").GetString().ShouldBe("Explain (Fixture)");
        var title = Named(doc.GetProperty("parts"), "title");
        title.GetProperty("title").GetString().ShouldBe("Title <script>&'");
        title.GetProperty("description").GetString().ShouldBe("The short name of the item, Größe included.");
        title.GetProperty("schema").GetProperty("aw-message").GetProperty("pattern").GetString().ShouldBe("Title must not be blank.");
        title.GetProperty("schema").GetProperty("description").GetString().ShouldBe("The short name of the item, Größe included.");
        var task = Named(doc.GetProperty("types"), "task");
        task.GetProperty("partRefinements").EnumerateArray().Single().GetProperty("schema").GetProperty("description").GetString()
            .ShouldBe("Tasks stay under 14 points.");
        var create = task.GetProperty("create").GetProperty("output").GetProperty("schema");
        create.GetProperty("title").GetString().ShouldBe("Create a task");
        create.GetProperty("description").GetString().ShouldBe("What a dev files to start a task.");
        create.GetProperty("properties").GetProperty("title").GetProperty("allOf")[0].GetProperty("title").GetString().ShouldBe("Task title");
        create.GetProperty("properties").GetProperty("title").GetProperty("allOf")[0].GetProperty("description").GetString().ShouldBe("One line naming the work.");
        var review = Move(doc, "task", "working", "review").GetProperty("output").GetProperty("schema");
        review.GetProperty("title").GetString().ShouldBe("Ask for review");
        review.GetProperty("description").GetString().ShouldBe("What a dev sends when the work is ready.");
        review.GetProperty("properties").GetProperty("items").GetProperty("title").GetString().ShouldBe("Flags");
        review.GetProperty("properties").GetProperty("items").GetProperty("description").GetString().ShouldBe("Questions the reviewer should look at first.");
    }

    // TC-C4
    [Fact]
    public void Every_type_state_move_and_role_of_the_loaded_definition_is_exported_in_order()
    {
        var path = Path.Combine(Root, "samples", "agentworkflow.workflow.yaml");
        var def = Load(path);
        var doc = JsonDocument.Parse(Export(path)).RootElement;

        doc.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ShouldBe(def.Reads!.Stages.Keys);
        foreach (var (type, states) in def.Reads.Stages)
        {
            var exported = Named(doc.GetProperty("types"), type).GetProperty("states");
            exported.EnumerateArray().Select(s => s.GetProperty("name").GetString()).ShouldBe(states.Keys);
            foreach (var state in states.Keys)
            {
                var expected = def.Actions.Where(a => (a.Type is null || a.Type == type) && a.From == state).Select(ActionFacts.Trigger);
                Named(exported, state).GetProperty("moves").EnumerateArray().Select(m => m.GetProperty("trigger").GetString()).ShouldBe(expected);
            }
        }

        var roles = def.Actions.SelectMany(a => a.Roles).Concat(def.Reads.Access!.Declared).Where(r => r != "system").Distinct().Order(StringComparer.Ordinal);
        doc.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(roles);
    }

    // TC-C5
    [Fact]
    public void Moves_carry_claim_event_stay_return_and_filing_facts()
    {
        var doc = Explain();

        var start = Move(doc, "task", "open", "start");
        start.GetProperty("claim").GetProperty("lease").GetString().ShouldBe("7200s");
        start.TryGetProperty("on", out _).ShouldBeFalse();
        var expire = Move(doc, "task", "working", "lease-expired");
        expire.GetProperty("on").GetString().ShouldBe("lease-expired");
        expire.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ShouldBe(["system"]);
        Move(doc, "task", "working", "note").TryGetProperty("to", out _).ShouldBeFalse();
        Move(doc, "task", "in-review", "send-back").GetProperty("returns").GetBoolean().ShouldBeTrue();
        Move(doc, "task", "working", "review").GetProperty("output").GetProperty("files").EnumerateArray().Select(f => f.GetString()).ShouldBe(["flag"]);
        Move(doc, "task", "in-review", "approve").TryGetProperty("returns", out _).ShouldBeFalse();
        Move(doc, "task", "in-review", "approve").TryGetProperty("claim", out _).ShouldBeFalse();
    }

    // TC-C6
    [Fact]
    public void Stage_context_is_exported_on_claim_moves_only()
    {
        var doc = Explain();

        var reads = Move(doc, "task", "open", "start").GetProperty("claim").GetProperty("reads").EnumerateArray().Single();
        reads.GetProperty("role").GetString().ShouldBe("dev");
        reads.GetProperty("parts").EnumerateArray().Select(p => p.GetString()).ShouldBe(["title"]);
        reads.GetProperty("parentParts").EnumerateArray().Select(p => p.GetString()).ShouldBe(["title"]);
        var working = Named(Named(doc.GetProperty("types"), "task").GetProperty("states"), "working");
        working.GetRawText().ShouldNotContain("\"reads\"");
        working.GetRawText().ShouldNotContain("\"claim\"");
    }

    // TC-C7
    [Fact]
    public void The_target_is_the_first_transition_and_do_lists_every_step()
    {
        var calls = new CommandCall[] { new("transition", new Dictionary<string, object?> { ["to"] = "x" }), new("transition", new Dictionary<string, object?> { ["to"] = "y" }) };
        var action = new ActionDefinition("go", "a", new EventMatch("submit", new Dictionary<string, object?> { ["trigger"] = "go" }), ["dev"], Do: calls, Type: "t");
        var stages = new Dictionary<string, IReadOnlyDictionary<string, StageContext>>
        {
            ["t"] = new Dictionary<string, StageContext> { ["a"] = new([], []), ["x"] = new([], []), ["y"] = new([], []) },
        };
        var def = new CombinedDefinition([action], new Dictionary<string, string> { ["t"] = "a" }, Substitute.For<ICommandRegistry>(), Reads: new DefinitionReads(stages, [], []));

        var json = JsonDocument.Parse(WorkflowExportJson.Serialize(WorkflowExport.Of(def, "hand"))).RootElement;

        var move = Move(json, "t", "a", "go");
        move.GetProperty("to").GetString().ShouldBe("x");
        move.GetProperty("do").EnumerateArray().Select(c => c.GetProperty("inputs").GetProperty("to").GetString()).ShouldBe(["x", "y"]);
    }

    // TC-C8
    [Fact]
    public void Empty_values_are_omitted_and_states_and_moves_arrays_stay()
    {
        var doc = Explain();

        var estimate = Named(doc.GetProperty("parts"), "estimate");
        var task = Named(doc.GetProperty("types"), "task");
        Named(doc.GetProperty("types"), "flag").TryGetProperty("create", out _).ShouldBeFalse();
        Named(doc.GetProperty("types"), "flag").TryGetProperty("partRefinements", out _).ShouldBeFalse();
        estimate.GetProperty("title").GetString().ShouldBe("Estimate");
        Named(task.GetProperty("states"), "done").GetProperty("moves").GetArrayLength().ShouldBe(0);
        Named(task.GetProperty("states"), "done").GetProperty("terminal").GetBoolean().ShouldBeTrue();
        var note = Move(doc, "task", "working", "note");
        note.GetProperty("do").EnumerateArray().Single().TryGetProperty("inputs", out _).ShouldBeFalse();
        note.TryGetProperty("before", out _).ShouldBeFalse();
        note.TryGetProperty("output", out _).ShouldBeFalse();
        Regex.IsMatch(doc.GetRawText(), "\"(title|description)\":\"\"").ShouldBeFalse();
    }

    [Fact]
    public void A_definition_without_an_id_is_named_by_the_fallback()
    {
        var dir = Directory.CreateTempSubdirectory("aw-export-id").FullName;
        try
        {
            var path = Path.Combine(dir, "my.workflow.yaml");
            File.WriteAllText(path, File.ReadAllText(Path.Combine(Root, "samples", "kanban.workflow.yaml")).Replace("id: Kanban\n", "").Replace("output: {schema: schemas/kanban-create.json}", ""));
            var def = Load(path);

            def.Id.ShouldBeNull();
            WorkflowExport.Of(def, "my").Workflow.Id.ShouldBe("my");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // TC-C11
    [Fact]
    public void The_text_is_lf_two_space_indented_with_one_trailing_newline_and_no_timestamp()
    {
        var text = Export(ExplainPath);

        text.ShouldNotContain("\r");
        text.ShouldNotStartWith("\uFEFF");
        text.ShouldEndWith("}\n");
        text.ShouldNotEndWith("\n\n");
        text.Split('\n').Where(l => l.Length > 0).ShouldAllBe(l => (l.Length - l.TrimStart(' ').Length) % 2 == 0);
        text.Split('\n')[1].ShouldStartWith("  \"format\"");
        Regex.IsMatch(text, @"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}").ShouldBeFalse();
        text.ShouldNotContain(Root);
        text.ShouldNotContain(Root.Replace('\\', '/'));
    }

    // TC-C12
    [Fact]
    public void Html_significant_and_non_ASCII_characters_are_written_as_unicode_escapes_and_round_trip()
    {
        var text = Export(ExplainPath);

        text.ShouldContain("Title \\u003Cscript\\u003E\\u0026\\u0027");
        text.ShouldContain("Gr\\u00F6\\u00DFe");
        text.ShouldNotContain("<");
        text.ShouldNotContain("&");
        text.ShouldNotContain("'");
        text.Any(c => c > 127).ShouldBeFalse();
        JsonDocument.Parse(text).RootElement.GetProperty("parts")[0].GetProperty("title").GetString().ShouldBe("Title <script>&'");
    }
}
