using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Whole-file PUT would clobber concurrent edits; writes must be token-checked PATCH.
// Create (POST temp + MOVE) and temp cleanup (DELETE) are confined to members whose inputs keep them off item notes.
public partial class StoreWriteFitnessTests
{
    private const string ClientFile = "ObsidianClient.cs";

    [GeneratedRegex("""HttpMethod\s*\.\s*Put\b|"put"|\bPut\w*Async\s*\(""", RegexOptions.IgnoreCase)]
    private static partial Regex PutUsage();

    [GeneratedRegex("""HttpMethod\s*\.\s*Post\b|"post"|\.\s*Post(AsJson)?Async\s*\(""", RegexOptions.IgnoreCase)]
    private static partial Regex PostUsage();

    [GeneratedRegex("\"move\"", RegexOptions.IgnoreCase)]
    private static partial Regex MoveUsage();

    [GeneratedRegex("""HttpMethod\s*\.\s*Delete\b|"delete"|\.\s*DeleteAsync\s*\(""", RegexOptions.IgnoreCase)]
    private static partial Regex DeleteUsage();

    // A member starts at class-member indentation; its body and continuations are indented deeper.
    [GeneratedRegex(@"^ {4}(?![ {}])", RegexOptions.Multiline)]
    private static partial Regex MemberStart();

    // SearchAsync POSTs a read-only query to /search/, never to /vault/.
    public static TheoryData<string, string[]> Rules => new()
    {
        { "post", ["CreateNoteAsync", "SearchAsync"] },
        { "move", ["CreateNoteAsync"] },
        { "delete", ["ITempNoteStore.DeleteTempNoteAsync"] },
    };

    private static Regex Detector(string verb) => verb switch
    {
        "post" => PostUsage(),
        "move" => MoveUsage(),
        _ => DeleteUsage(),
    };

    private static IEnumerable<(string Path, string Text)> InfrastructureSources() =>
        SourceTree.CSharpFiles("AgentWorkflow.Infrastructure")
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f), File.ReadAllText(f)));

    internal static IEnumerable<string> Offenders(IEnumerable<(string Path, string Text)> sources, Regex detector, IReadOnlyList<string> allowedMembers) =>
        sources.SelectMany(s => detector.Matches(s.Text)
            .Where(m => Path.GetFileName(s.Path) != ClientFile || !allowedMembers.Contains(MemberAt(s.Text, m.Index)))
            .Select(m => $"{s.Path}: {m.Value}"));

    // The member's name is the identifier before the first '(' on its declaration line.
    private static string? MemberAt(string text, int index)
    {
        var start = MemberStart().Matches(text).LastOrDefault(m => m.Index <= index);
        if (start is null)
        {
            return null;
        }

        var line = text[start.Index..].Split('\n', 2)[0];
        return Regex.Match(line, @"([\w.]+)\s*(<[^>(]*>)?\s*\(") is { Success: true } name ? name.Groups[1].Value : null;
    }

    [Fact]
    public void Infrastructure_never_issues_a_put()
    {
        var offenders = SourceTree.CSharpFiles("AgentWorkflow.Infrastructure")
            .Where(f => PutUsage().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f));

        offenders.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void Vault_verbs_appear_only_in_their_allowed_members(string verb, string[] allowed) =>
        Offenders(InfrastructureSources(), Detector(verb), allowed).ShouldBeEmpty();

    [Theory]
    [MemberData(nameof(Rules))]
    public void Allowed_members_exist_and_use_their_verb(string verb, string[] allowed)
    {
        var client = InfrastructureSources().Single(s => Path.GetFileName(s.Path) == ClientFile).Text;

        Detector(verb).Matches(client).Select(m => MemberAt(client, m.Index)).Distinct().ShouldBe(allowed, ignoreOrder: true);
    }

    [Fact]
    public void Offender_check_flags_a_verb_outside_its_member()
    {
        const string source = """
            public sealed class ObsidianClient
            {
                public Task CreateNoteAsync(WorkItemId id)
                {
                    var ok = new HttpMethod("MOVE");
                }

                private Task Other() => Send(new HttpMethod("MOVE"));
            }
            """;

        Offenders([("src/X/" + ClientFile, source)], MoveUsage(), ["CreateNoteAsync"])
            .ShouldHaveSingleItem().ShouldContain("MOVE");
        Offenders([("src/X/Other.cs", source)], MoveUsage(), ["CreateNoteAsync"]).Count().ShouldBe(2);
    }

    [Theory]
    [InlineData("new HttpRequestMessage(HttpMethod.Put, uri)")]
    [InlineData("await http.PutAsync(uri, body, ct)")]
    [InlineData("await http.PutAsJsonAsync(uri, body, ct)")]
    [InlineData("new HttpMethod(\"PUT\")")]
    public void Detector_catches_put(string source) => PutUsage().IsMatch(source).ShouldBeTrue();

    [Theory]
    [InlineData("new HttpRequestMessage(HttpMethod.Patch, uri)")]
    [InlineData("await OutputAsync(ct)")]
    [InlineData("var input = ComputeAsync();")]
    public void Detector_ignores_non_put(string source) => PutUsage().IsMatch(source).ShouldBeFalse();

    [Theory]
    [InlineData("post", "new HttpRequestMessage(HttpMethod.Post, uri)")]
    [InlineData("post", "await http.PostAsync(uri, body, ct)")]
    [InlineData("post", "await http.PostAsJsonAsync(uri, body, ct)")]
    [InlineData("post", "new HttpMethod(\"POST\")")]
    [InlineData("move", "new HttpMethod(\"MOVE\")")]
    [InlineData("move", "new HttpMethod(\"move\")")]
    [InlineData("delete", "new HttpRequestMessage(HttpMethod.Delete, uri)")]
    [InlineData("delete", "await http.DeleteAsync(uri, ct)")]
    [InlineData("delete", "new HttpMethod(\"DELETE\")")]
    public void Detector_catches_vault_verbs(string verb, string source) => Detector(verb).IsMatch(source).ShouldBeTrue();

    [Theory]
    [InlineData("post", "var hits = await PostProcess(x);")]
    [InlineData("post", "var p = options.Postfix;")]
    [InlineData("move", "items.Remove(x); var removed = true;")]
    [InlineData("move", "await RemoveAsync(ct)")]
    [InlineData("delete", "await store.DeleteTempNoteAsync(name, ct)")]
    [InlineData("delete", "new HttpRequestMessage(HttpMethod.Get, uri)")]
    public void Detector_ignores_other_calls(string verb, string source) => Detector(verb).IsMatch(source).ShouldBeFalse();
}
