using System.Text;
using System.Text.Json;
using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// Read envelopes are pure ASCII, so decoding the CLI's stdout with any console code page cannot corrupt a note.
public sealed class ObsidianAsciiEnvelopeTests : ObsidianRigBase
{
    private const string Id = "AGENTWF-US-0001";

    [Theory]
    [InlineData("é中\"`\\r\n")]
    [InlineData("\U0001F600 \"quoted\" ü")]
    public async Task Read_envelope_is_ascii_and_decodes_to_the_note(string body)
    {
        var (_, runner) = NewStore();
        var note = $"---\nstate: s\nid: {Id}\n---\n{string.Concat(Enumerable.Repeat(body, 20000))}";
        runner.Edit($"{Folder}/{Id}.md", note);

        var raw = await runner.Eval(AgentWorkflow.Stores.Obsidian.ObsidianScripts.Read($"{Folder}/{Id}.md", Id), Ct);

        raw.IsOk.ShouldBeTrue(raw.Violation?.Message);
        raw.Value!.ShouldAllBe(c => c < 0x7f);
        using var doc = JsonDocument.Parse(raw.Value!);
        doc.RootElement.GetProperty("v").GetProperty("text").GetString().ShouldBe(note);
    }

    [Fact]
    public async Task Error_envelope_is_ascii()
    {
        var (_, runner) = NewStore();

        var raw = await runner.Eval(AgentWorkflow.Stores.Obsidian.ObsidianScripts.Read($"{Folder}/é.md", "é"), Ct);

        raw.Value!.ShouldAllBe(c => c < 0x7f);
        raw.Value!.ShouldContain("unknown-item");
    }
}
