using AgentWorkflow.Core.Tests;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Cli;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Architecture;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Cli;

// The presets `aw setup` can write ship inside the tool: the catalog (samples/presets.yaml), each preset workflow and the schema files, embedded from samples/.
public sealed partial class PresetAssetsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-presets").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Samples => Path.Combine(SourceTree.Root, "samples");

    [GeneratedRegex(@"schema:\s*(schemas/[A-Za-z0-9._-]+\.json)")]
    private static partial Regex SchemaRef();

    private static IReadOnlyDictionary<string, string> Catalog()
    {
        var stream = new YamlStream();
        using (var reader = new StringReader(File.ReadAllText(Path.Combine(Samples, "presets.yaml")))) stream.Load(reader);
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        return root.Children.ToDictionary(kv => ((YamlScalarNode)kv.Key).Value!, kv => ((YamlScalarNode)((YamlMappingNode)kv.Value)["workflow"]).Value!);
    }

    public static TheoryData<string> Names => new(Catalog().Keys.ToArray());

    // TC-P1
    [Fact]
    public void The_catalog_names_each_preset_with_a_description_and_an_existing_workflow()
    {
        var stream = new YamlStream();
        using (var reader = new StringReader(File.ReadAllText(Path.Combine(Samples, "presets.yaml")))) stream.Load(reader);
        var root = (YamlMappingNode)stream.Documents[0].RootNode;

        root.Children.Count.ShouldBeGreaterThanOrEqualTo(2);
        foreach (var (key, value) in root.Children)
        {
            var entry = (YamlMappingNode)value;
            ((YamlScalarNode)entry["description"]).Value.ShouldNotBeNullOrWhiteSpace(((YamlScalarNode)key).Value);
            File.Exists(Path.Combine(Samples, ((YamlScalarNode)entry["workflow"]).Value!)).ShouldBeTrue(((YamlScalarNode)key).Value);
        }
    }

    [Fact]
    public void Every_preset_names_the_starter_catalog_and_the_tool_ships_it()
    {
        var assets = new EmbeddedSetupAssets();

        var presets = Presets.Catalog(assets);

        presets.Select(p => p.Name).ShouldBe(Catalog().Keys);
        presets.Select(p => p.Commands).Distinct().ShouldBe(["starter.commands.yaml"]);
        assets.Presets.ShouldContainKey("starter.commands.yaml");
    }

    // TC-P2: every embedded preset file is byte-equal to its samples/ source, and every schema a preset references is embedded.
    [Fact]
    public void Embedded_preset_files_equal_their_sources_and_carry_every_referenced_schema()
    {
        var presets = new EmbeddedSetupAssets().Presets;

        presets.ShouldContainKey("presets.yaml");
        foreach (var (path, text) in presets) text.ShouldBe(File.ReadAllText(Path.Combine(Samples, path)), path);
        foreach (var workflow in Catalog().Values)
        {
            presets.ShouldContainKey(workflow);
            foreach (Match m in SchemaRef().Matches(presets[workflow])) presets.ShouldContainKey(m.Groups[1].Value, workflow);
        }
    }

    // TC-P3
    [Theory]
    [MemberData(nameof(Names))]
    public void Every_preset_loads_through_the_server_validator(string name)
    {
        var catalog = SampleRepo.Catalog(new HostLayout(_dir));
        catalog.ShouldNotBeNull();
        catalog.Specs().ShouldNotBeEmpty();
        var store = new FileStateStore(Path.Combine(_dir, "items"));

        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(Samples, Catalog()[name]), catalog: catalog, workflowId: "default");

        built.IsOk.ShouldBeTrue($"{name}: {built.Violation?.Code} {built.Violation?.Message}");
    }

    // TC-P4 (flag 068.presets.1, option a): the root ships CARD-; setup keeps it, and after US-147 the project prefix goes in front of it (P-CARD-).
    [Fact]
    public void The_kanban_preset_is_one_card_type_with_todo_doing_and_done_and_keeps_the_CARD_prefix_that_US_147_prepends_to()
    {
        var loaded = EngineWorld.Load(Path.Combine(Samples, "kanban.workflow.yaml"));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var def = loaded.Value!;
        ActionDefinition Act(string name) => def.Actions.Single(a => a.Name == name);
        bool Calls(string action, string command) => (Act(action).Do ?? []).Any(c => c.Name == command);

        def.Actions.Select(a => a.Type).Distinct().ShouldBe(["card"]);
        def.Initials.ShouldBe(new Dictionary<string, string> { ["card"] = "todo" });
        def.Actions.Where(a => a.Type == "card").Select(a => a.From).Where(f => f != "@new").Distinct().Order().ShouldBe(["doing", "todo"]);
        def.Terminal!["card"].ShouldBe(["done"]);
        def.RootIds!["card"].Prefix.ShouldBe("CARD-");

        Act("card:@new/create").Roles.Order().ShouldBe(["agent", "human"]);
        Calls("card:todo/start", "lease-take").ShouldBeTrue("start takes a lease");
        Calls("card:doing/finish", "lease-release").ShouldBeTrue("doing to done frees the lease");
        Calls("card:doing/return", "lease-release").ShouldBeTrue("doing to todo frees the lease");
        Calls("card:doing/expire", "lease-release").ShouldBeTrue("an expired lease is freed");
        Act("card:doing/expire").On.Name.ShouldBe("lease-expired");
        Act("card:doing/expire").Roles.ShouldBe(["system"]);
        new[] { "card:doing/finish", "card:doing/return", "card:doing/expire" }
            .Select(a => (Act(a).Do ?? []).First(c => c.Name == "transition").Inputs!["to"]).ShouldBe(["done", "todo", "todo"]);
        (Act("card:todo/start").Do ?? []).First(c => c.Name == "transition").Inputs!["to"].ShouldBe("doing");
    }

    // TC-P5: the process is data; no src file names a preset, type, or state.
    [Fact]
    public void No_source_file_names_a_preset_card_or_kanban_state()
    {
        var hits = Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), "\"(kanban|card|todo|doing)\"")).ToList();

        hits.ShouldBeEmpty();
    }
}
