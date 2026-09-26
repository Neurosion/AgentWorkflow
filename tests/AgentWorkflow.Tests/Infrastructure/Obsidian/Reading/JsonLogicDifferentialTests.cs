using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// Property: the pre-filter (translated query ∪ legacy search) never drops a note whose item satisfies the spec.
public class JsonLogicDifferentialTests
{
    private const string Folder = "notes";
    private const int NotesPerSeed = 40;
    private const int SpecsPerSeed = 100;

    private static readonly string[] Words =
        ["task", "done", "AW-1", "true", "Yes", "12", ".inf", "0x1A", "~", "missing-status", "missing-type", " x"];

    private static readonly string[] Ids = ["AW-1", "AW-2", "AW-1-T1", "AW-10"];

    private static readonly string[] Kinds = ["depends-on", "blocks", "supersedes", "up"];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 100)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Translated_query_never_under_matches(int seed)
    {
        var random = new Random(seed);
        var options = new ObsidianReadingOptions { QueryableSections = { "Plan" }, RelationKinds = { "supersedes" } };
        var assembler = new NoteAssembler(new LegacyNoteParser(new LegacyReadingOptions()), options);
        var notes = Enumerable.Range(0, NotesPerSeed).Select(_ =>
        {
            var id = new WorkItemId(Pick(random, Ids));
            var markdown = Note(random);
            var item = assembler.Assemble(id, new ConcurrencyToken("v"), markdown, ChildIndex.Empty).Item.Value;
            var contexts = new[] { false, true }.Select(yaml11 => PluginNote.Context(NotePaths.PathOf(id, Folder), markdown, yaml11)).ToList();
            return (Markdown: markdown, Item: item, Contexts: contexts);
        }).ToList();

        var translator = new JsonLogicTranslator(ObsidianQueryCapabilities.For(options), Folder);
        for (var s = 0; s < SpecsPerSeed; s++)
        {
            var spec = Spec(random, 3);
            var query = translator.Translate(spec).ShouldBeOfType<Outcome<JsonNode>.Ok>().Value;
            foreach (var (markdown, _, contexts) in notes.Where(n => spec.IsSatisfiedBy(n.Item)))
            {
                // Plain predicate, not ShouldAllBe: compiling its expression tree per note dominated the run time.
                if (!contexts.All(c => JsonLogic.Truthy(JsonLogic.Apply(query, c)) || JsonLogic.Truthy(JsonLogic.Apply(JsonLogicTranslator.LegacyNotes, c))))
                {
                    Assert.Fail($"Pre-filter dropped a match.\nquery={query.ToJsonString()}\nnote:\n{markdown}");
                }
            }
        }
    }

    private static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    private static ISpecification<WorkItem> Spec(Random random, int depth) => random.Next(depth > 0 ? 9 : 5) switch
    {
        0 => new FieldEquals<WorkItem>(Field(random), Value(random)),
        1 => new FieldIn<WorkItem>(Field(random), [Value(random), Value(random)]),
        2 => new TagContains(Pick(random, Words).Trim() is { Length: > 0 } tag ? tag : "t"),
        3 => new RelationTo(new RelationKind(Pick(random, Kinds[..3])), new WorkItemId(Pick(random, Ids))),
        4 => WorkItemQuery.ChildOf(new WorkItemId(Pick(random, Ids))),
        5 or 6 => new Not<WorkItem>(Spec(random, depth - 1)),
        7 => new And<WorkItem>(Spec(random, depth - 1), Spec(random, depth - 1)),
        _ => new Or<WorkItem>(Spec(random, depth - 1), Spec(random, depth - 1)),
    };

    private static Field<WorkItem> Field(Random random) => Pick(random, WorkItemFields.All.Where(f => f != WorkItemFields.Tags).ToList());

    private static string Value(Random random) => random.Next(3) == 0 ? Pick(random, Ids) : Pick(random, Words);

    private static string Note(Random random)
    {
        var lines = new List<string> { $"type: {Scalar(random)}" };
        foreach (var key in new[] { "status", "title", "priority" })
        {
            Maybe(random, lines, $"{key}: {Scalar(random)}");
        }

        Maybe(random, lines, $"parent: {Links(random)}");
        Maybe(random, lines, Pick(random, new[]
        {
            $"lease:\n  owner: {Scalar(random)}\n  expires: 2026-09-26T12:00:00Z",
            $"lease:\n  owner: {Scalar(random)}",
            $"lease: {Scalar(random)}",
        }));
        Maybe(random, lines, $"tags: {Pick(random, new[] { Scalar(random), $"[{Scalar(random)}, {Scalar(random)}]" })}");
        foreach (var kind in Kinds)
        {
            Maybe(random, lines, $"{kind}: {Links(random)}");
        }

        return Notes.With(string.Join('\n', lines), $"## Plan\n\nSee [[{Pick(random, Ids)}]].\n");
    }

    private static void Maybe(Random random, List<string> lines, string line)
    {
        if (random.Next(3) > 0)
        {
            lines.Add(line);
        }
    }

    private static string Scalar(Random random)
    {
        var word = Pick(random, Words);
        return random.Next(3) switch
        {
            0 => $"\"{word}\"",
            1 when word.Trim() == word && word.Length > 0 => word,
            _ => $"'{word}'",
        };
    }

    private static string Links(Random random)
    {
        string Link() => Pick(random, new[] { $"[[{Pick(random, Ids)}]]", $"[[{Pick(random, Ids)}|alias]]", $"[[ {Pick(random, Ids)} ]]", Pick(random, Ids) });
        return random.Next(4) switch
        {
            0 => $"\"{Link()}\"",
            1 => $"[\"{Link()}\"]",
            2 => $"[\"{Link()}\", \"{Link()}\"]",
            _ => Scalar(random),
        };
    }
}
