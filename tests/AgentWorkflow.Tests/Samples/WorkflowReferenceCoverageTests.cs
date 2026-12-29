using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Definitions;
using AgentWorkflow.Core.Tests;
using AgentWorkflow.Tests.Architecture;
using NSubstitute;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Samples;

// docs/workflow-reference.md has a table row and a loading example for every keyword in ProductYamlKeywords.
// A yaml fence says where its text belongs: `yaml` (document root), `yaml type`, `yaml states`, `yaml actions`, `yaml action`
// (keys of one action) or `yaml catalog` (command catalog). A fragment is laid over the base workflow below and loaded.
public sealed partial class WorkflowReferenceCoverageTests
{
    private const string Reference = "docs/workflow-reference.md";

    private const string Base = """
        id: reference
        roles: [architect, dev, human, pm, reviewer]
        actions:
          claim: {lease: true}
          leave: {if: {lease-claimed-by: true}, do: [lease-release]}
          obsoleted: {roles: [human, system], to: obsolete, do: [lease-release]}
        label: title
        parts:
          title: {type: string}
          summary: {type: string}
          description: {type: string, contentMediaType: text/markdown, title: Description}
          technical-direction: {type: string, contentMediaType: text/markdown, title: Technical Direction}
          answer: {type: string}
          scope: {type: array, items: {type: string}}
          tags: {type: array, items: {type: string}}
          size: {type: string}
          rank: {type: integer}
          estimate: {type: number}
          links: {type: object}
          depends-on: {type: array, items: {type: string}, aw-link: depends-on}
          criteria:
            type: array
            items: {type: object, properties: {id: {type: string}, text: {type: string}}}
            aw-key: id
            aw-mint: {key: id, prefix: AC, shorthand: text}
            aw-edit: {replace: set, append: concat}
        links:
          - {name: depends-on, sources: [story, task], targets: [story, task], cardinality: many, inverse: required-by}
        path-sets:
          docs: ["docs/**/*.md"]
        types:
          story:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: architect}
                  started: {roles: human, to: done, do: [lease-release]}
              done: {satisfies-dependencies: true}
          task:
            file-scope: scope
            initial: backlog
            shared:
              - {in: non-terminal, actions: {obsoleted: }}
            states:
              backlog:
                actions:
                  claim: {roles: dev}
                  skip: {roles: human, to: done, do: [lease-release]}
              building:
                actions:
                  stop: {roles: human, to: backlog, do: [lease-release]}
              in-review:
                actions:
                  accept: {roles: human, to: done}
              merging:
                actions:
                  merged: {roles: human, to: done}
              ready:
                actions:
                  go: {roles: human, to: in-progress}
              in-progress:
                actions:
                  complete: {roles: human, to: done}
              rework:
                actions:
                  redo: {roles: human, to: backlog}
              needs-human:
                actions:
                  reopen: {roles: human, to: backlog}
              awaiting-decision:
                actions:
                  resume: {roles: system, on: child-settled, to: return}
              done: {satisfies-dependencies: true}
              obsolete: {}
          finding:
            initial: open
            states:
              open:
                actions:
                  fixed: {roles: dev, to: done}
              done: {satisfies-dependencies: true}
          decision:
            initial: open
            states:
              open:
                actions:
                  answer: {roles: human, to: answered}
              answered: {satisfies-dependencies: true}
        """;

    // The schema files the examples name.
    private static readonly Dictionary<string, string> Schemas = new()
    {
        ["story-architected"] = Closed("technical-direction"),
        ["decision-answer"] = Closed("answer"),
        ["idea-create"] = Closed("title", "summary"),
        ["story-refine"] = Closed("title", "summary", "extra-criteria"),
        ["story-planned"] = Closed("items"),
        ["task-create"] = Closed("title", "scope"),
        ["review"] = Closed("outcome", "findings", "met", "unmet", "unmet-reasons", "note"),
    };

    // Each set with the heading whose table documents it.
    private static readonly (string Set, string Heading, IReadOnlyList<string> Keywords)[] Sets =
    [
        ("Meta", "## Root keys", ProductYamlKeywords.Meta),
        ("Type", "## Types", ProductYamlKeywords.Type),
        ("State", "## States", ProductYamlKeywords.State),
        ("Action", "## Actions", ProductYamlKeywords.Action),
        ("SharedFor", "## Shared rules", ProductYamlKeywords.SharedFor),
        ("Link", "## Links", ProductYamlKeywords.Link),
        ("LinkGuard", "### Link guards", ProductYamlKeywords.LinkGuard),
        ("Output", "## Output", ProductYamlKeywords.Output),
        ("Effect", "## Effects", ProductYamlKeywords.Effect),
        ("Guard", "## Guards", ProductYamlKeywords.Guard),
        ("Part", "### Part keywords", ProductYamlKeywords.Part),
    ];

    [GeneratedRegex(@"^```yaml(?: (?<place>\w+))?\n(?<body>.*?)^```$", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"^\| (?<cell>`[^`]+`(?:, `[^`]+`)*) \|", RegexOptions.Multiline)]
    private static partial Regex Row();

    [GeneratedRegex("`(?<name>[^`]+)`")]
    private static partial Regex Span();

    private static readonly Lazy<string> Doc = new(() => File.ReadAllText(Path.Combine(SourceTree.Root, Reference)).ReplaceLineEndings("\n"));

    private static List<(string Place, string Body)> Examples() =>
        [.. Fence().Matches(Doc.Value).Select(m => (m.Groups["place"].Value, m.Groups["body"].Value))];

    private static string Closed(params string[] properties) =>
        JsonSerializer.Serialize(new { type = "object", additionalProperties = false, properties = properties.ToDictionary(p => p, _ => new object()) });

    // TC-R1
    [Fact]
    public void Reference_EveryKeyword()
    {
        var used = new HashSet<(string Set, string Key)>();
        foreach (var (place, body) in Examples().Where(e => e.Place != "catalog"))
        {
            var (document, wrappers) = Place(place, body);
            Collect(document, wrappers, used);
        }

        foreach (var (set, heading, keywords) in Sets)
        {
            Documented(heading).ShouldBe(keywords, ignoreOrder: true, customMessage: $"table under '{heading}'");
            keywords.Where(k => !used.Contains((set, k))).ShouldBeEmpty($"{set} keywords with no yaml example");
        }

        ProductYamlKeywords.All.ShouldBe(Sets.SelectMany(s => s.Keywords).Distinct(), ignoreOrder: true);
    }

    // TC-R2
    [Fact]
    public void Reference_ExamplesWork()
    {
        var examples = Examples();
        examples.Count.ShouldBe(Regex.Count(Doc.Value, "^```yaml", RegexOptions.Multiline), "a yaml fence the test cannot read");
        var schemas = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"aw-reference-{Guid.NewGuid():N}"));
        try
        {
            var folder = schemas.CreateSubdirectory("schemas").FullName;
            foreach (var (name, json) in Schemas) File.WriteAllText(Path.Combine(folder, name + ".json"), json);
            var clock = Substitute.For<IClock>();
            var loader = new ProductYamlLoader(
                [SampleRepo.Catalog(), new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
                 new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
                 new HierarchyCommands(), new GateCommands()],
                schemaRoot: schemas.FullName);
            Load(loader, Base).ShouldBeNull("the base workflow");

            var failures = new List<string>();
            foreach (var (place, body) in examples)
            {
                var problem = place == "catalog"
                    ? CatalogCommandSource.Parse(body, new HostLayout(schemas.FullName)).Violation?.Message
                    : Load(loader, Complete(place, body));
                if (problem is not null) failures.Add($"{body.Split('\n')[0]}: {problem}");
            }

            failures.ShouldBeEmpty();
        }
        finally
        {
            schemas.Delete(recursive: true);
        }
    }

    // TC-R3
    [Fact]
    public void Keywords_LoaderUsesSameSets()
    {
        static string[] Loader(string field) =>
            (string[])typeof(ProductYamlLoader).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        Loader("MetaKeys").ShouldBe(ProductYamlKeywords.Meta);
        Loader("TypeKeys").ShouldBe(ProductYamlKeywords.Type);
        Loader("StateKeys").ShouldBe(ProductYamlKeywords.State);
        Loader("ActionKeys").ShouldBe(ProductYamlKeywords.Action);
        // `blocking` is a removed key: accepted by the key check only so the loader can say what replaced it.
        Loader("LinkKeys").ShouldBe([.. ProductYamlKeywords.Link, "blocking"]);
        Loader("SharedForKeys").ShouldBe(ProductYamlKeywords.SharedFor);
        Loader("LinkGuardKeys").ShouldBe(ProductYamlKeywords.LinkGuard);
        Loader("OutputKeys").ShouldBe(ProductYamlKeywords.Output);
        Loader("EffectKeys").ShouldBe(ProductYamlKeywords.Effect);
        Loader("GuardNames").ShouldBe(ProductYamlKeywords.Guard);
        ProductYamlKeywords.Part.ShouldBe(PartVocabulary.Readers.Keys);
    }

    private static string? Load(ProductYamlLoader loader, string yaml)
    {
        var loaded = loader.LoadCombined(yaml);
        return loaded.IsOk ? null : $"{loaded.Violation!.Code} {loaded.Violation.Message}";
    }

    private static List<string> Documented(string heading)
    {
        var start = Doc.Value.IndexOf($"\n{heading}\n", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1, $"no heading '{heading}'");
        var rest = Doc.Value[(start + heading.Length + 2)..];
        var end = rest.IndexOf("\n#", StringComparison.Ordinal);
        var section = end < 0 ? rest : rest[..end];
        return [.. Row().Matches(section).SelectMany(r => Span().Matches(r.Groups["cell"].Value).Select(s => s.Groups["name"].Value))];
    }

    private static YamlNode Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream.Documents[0].RootNode;
    }

    // The fragment at its place in a document, with the mappings added around it: their keys are not the example's own.
    private static (YamlMappingNode Document, HashSet<YamlMappingNode> Wrappers) Place(string place, string body)
    {
        string[] path = place switch
        {
            "" => [],
            "type" => ["types", "task"],
            "states" => ["types", "task", "states"],
            "actions" => ["types", "task", "states", "backlog", "actions"],
            "action" => ["types", "task", "states", "backlog", "actions", "probe"],
            _ => throw new InvalidOperationException($"unknown yaml fence place '{place}'"),
        };
        var node = (YamlMappingNode)Parse(body);
        var wrappers = new HashSet<YamlMappingNode>(ReferenceEqualityComparer.Instance);
        foreach (var key in path.Reverse())
        {
            node = new YamlMappingNode { { key, node } };
            wrappers.Add(node);
        }
        return (node, wrappers);
    }

    // A whole workflow loads as written; anything less is laid over the base.
    private static string Complete(string place, string body)
    {
        var (document, _) = Place(place, body);
        if (document.Children.ContainsKey("id") && document.Children.ContainsKey("types")) return body;
        var merged = (YamlMappingNode)Parse(Base);
        Merge(merged, document);
        var writer = new StringWriter();
        new YamlStream(new YamlDocument(merged)).Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    private static void Merge(YamlMappingNode into, YamlMappingNode from)
    {
        foreach (var (key, value) in from.Children)
        {
            if (value is YamlMappingNode child && into.Children.TryGetValue(key, out var held) && held is YamlMappingNode target) Merge(target, child);
            else into.Children[key] = value;
        }
    }

    // Records each key of the example under the set the loader reads it from at that position.
    private static void Collect(YamlMappingNode document, HashSet<YamlMappingNode> wrappers, HashSet<(string, string)> used)
    {
        void Keys(string set, YamlMappingNode map)
        {
            if (wrappers.Contains(map)) return;
            foreach (var key in map.Children.Keys) used.Add((set, ((YamlScalarNode)key).Value!));
        }

        static YamlNode? At(YamlNode node, string key) => node is YamlMappingNode m && m.Children.TryGetValue(key, out var value) ? value : null;
        static IEnumerable<YamlMappingNode> Values(YamlNode? node) => node is YamlMappingNode m ? m.Children.Values.OfType<YamlMappingNode>() : [];
        static IEnumerable<YamlMappingNode> Items(YamlNode? node) => node is YamlSequenceNode s ? s.Children.OfType<YamlMappingNode>() : [];

        // `if:` is one guard map or a list of them.
        void Guards(YamlMappingNode holder)
        {
            if (At(holder, "if") is YamlMappingNode one) Keys("Guard", one);
            foreach (var each in Items(At(holder, "if"))) Keys("Guard", each);
        }

        void Output(YamlMappingNode holder)
        {
            if (At(holder, "output") is YamlMappingNode output) Keys("Output", output);
        }

        Keys("Meta", document);
        foreach (var part in Values(At(document, "parts"))) Keys("Part", part);
        var actions = Values(At(document, "actions")).ToList();
        foreach (var type in Values(At(document, "types")))
        {
            Keys("Type", type);
            if (At(type, "create") is YamlMappingNode create)
            {
                Guards(create);
                Output(create);
            }
            foreach (var shared in Items(At(type, "shared")))
            {
                Guards(shared);
                if (At(shared, "for") is not null) Keys("SharedFor", shared);
                actions.AddRange(Values(At(shared, "actions")));
            }
            foreach (var state in Values(At(type, "states")))
            {
                Keys("State", state);
                Output(state);
                actions.AddRange(Values(At(state, "actions")));
            }
        }
        foreach (var action in actions)
        {
            Keys("Action", action);
            Guards(action);
            Output(action);
            foreach (var effect in Items(At(action, "effects"))) Keys("Effect", effect);
        }
        foreach (var link in Items(At(document, "links")))
        {
            Keys("Link", link);
            foreach (var guard in Items(At(link, "if"))) Keys("LinkGuard", guard);
        }
    }
}
