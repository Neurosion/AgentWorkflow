using System.Security.Cryptography;
using System.Text;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.LegacyNotes;
using AgentWorkflow.Stores.Obsidian;

namespace AgentWorkflow.LegacyNotes.Tests;

// A part layout like the dogfood workflow's: a minted `criteria` list part under "Acceptance Criteria".
internal static class TestLayout
{
    private const string Yaml = """
        roles: [dev]
        label: title
        parts:
          title: {type: string}
          criteria:
            title: Acceptance Criteria
            type: array
            items:
              type: object
              additionalProperties: false
              required: [id, text]
              properties: {id: {type: string, pattern: "^AC[1-9][0-9]*$"}, text: {type: string, pattern: "\\S"}}
            aw-key: id
            aw-mint: {key: id, prefix: AC, shorthand: text}
        types:
          story:
            initial: open
            states:
              open: {}
          task:
            initial: backlog
            states:
              backlog: {}
        """;

    public static PartLayout Create()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("aw-legacy-layout").FullName, "workflow.yaml");
        File.WriteAllText(path, Yaml);
        var loaded = EngineWorld.Load(path);
        if (!loaded.IsOk) throw new InvalidOperationException(loaded.Violation!.Message);
        return PartLayout.Of(loaded.Value!.Parts ?? PartSet.Empty);
    }

    public static NoteCodec Codec() => new(Create());
}

// IObsidianTransport over a folder of .md files that records every call. A token is a hash of the text, as in the app.
internal sealed class FolderTransport(string root) : IObsidianTransport
{
    public List<string> Calls { get; } = [];

    public List<(string Id, long Token)> Writes { get; } = [];

    private string File(string path) => Path.Combine(root, Path.GetFileName(path));

    public static long TokenOf(string text) => BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0) & 0x1F_FFFF_FFFF_FFFF;

    public void Put(string id, string text) => System.IO.File.WriteAllText(Path.Combine(root, id + ".md"), text);

    public string Text(string id) => System.IO.File.ReadAllText(Path.Combine(root, id + ".md"));

    public string Checksums() =>
        string.Join('\n', Directory.EnumerateFiles(root).Order().Select(f => Path.GetFileName(f) + "=" + Convert.ToHexString(SHA256.HashData(System.IO.File.ReadAllBytes(f)))));

    public Task<Outcome<ObsidianNote>> Read(string path, string id, CancellationToken ct)
    {
        Calls.Add("Read");
        var file = File(path);
        return Task.FromResult<Outcome<ObsidianNote>>(System.IO.File.Exists(file)
            ? new Outcome<ObsidianNote>.Ok(new ObsidianNote(System.IO.File.ReadAllText(file), TokenOf(System.IO.File.ReadAllText(file))))
            : Outcome<ObsidianNote>.Fail("unknown-item", id));
    }

    public Task<Outcome<IReadOnlyList<ObsidianNoteEntry>>> List(string folder, ObsidianListFilter? filter, CancellationToken ct)
    {
        Calls.Add("List");
        IReadOnlyList<ObsidianNoteEntry> entries = [.. Directory.EnumerateFiles(root, "*.md").Order()
            .Select(f => new ObsidianNoteEntry(Path.GetFileNameWithoutExtension(f), System.IO.File.ReadAllText(f), TokenOf(System.IO.File.ReadAllText(f))))];
        return Task.FromResult<Outcome<IReadOnlyList<ObsidianNoteEntry>>>(new Outcome<IReadOnlyList<ObsidianNoteEntry>>.Ok(entries));
    }

    public Task<Outcome<long>> Write(string path, string id, long expectedToken, string text, CancellationToken ct)
    {
        Calls.Add("Write");
        Writes.Add((id, expectedToken));
        var file = File(path);
        if (!System.IO.File.Exists(file)) return Task.FromResult(Outcome<long>.Fail("unknown-item", id));
        if (TokenOf(System.IO.File.ReadAllText(file)) != expectedToken) return Task.FromResult(Outcome<long>.Fail("stale-token", id));
        System.IO.File.WriteAllText(file, text);
        return Task.FromResult<Outcome<long>>(new Outcome<long>.Ok(TokenOf(text)));
    }

    public Task<Outcome<IReadOnlyDictionary<string, long>>> Tokens(string folder, IReadOnlyList<string> ids, CancellationToken ct) => Other<IReadOnlyDictionary<string, long>>("Tokens");

    public Task<Outcome<long>> Create(string folder, string path, string id, string text, CancellationToken ct) => Other<long>("Create");

    public Task<Outcome<bool>> Delete(string path, string id, long expectedToken, CancellationToken ct) => Other<bool>("Delete");

    public Task<Outcome<long>> Bump(string path, long floor, CancellationToken ct) => Other<long>("Bump");

    public Task<Outcome<bool>> Unbump(string path, long number, CancellationToken ct) => Other<bool>("Unbump");

    public Task<Outcome<long>> Acquire(string key, string owner, long nowMs, long ttlMs, CancellationToken ct) => Other<long>("Acquire");

    public Task<Outcome<bool>> Release(string key, string owner, long untilMs, CancellationToken ct) => Other<bool>("Release");

    private Task<Outcome<T>> Other<T>(string call)
    {
        Calls.Add(call);
        return Task.FromResult(Outcome<T>.Fail("not-supported", call));
    }
}

// Notes copied from real legacy notes in the vault (ids and text shortened).
internal static class Fixtures
{
    // A task: transitions with an extra `cause` key, depends-on wikilinks, origin, lease: null, next-child, activities.
    public const string LegacyTask = """
        ---
        aw-create-nonce: e97434034e1444d78585083d66568a16
        type: task
        parent: "[[S1]]"
        state: done
        title: "Sample 11: pull-request flow tests on the command harness"
        depends-on:
          - "[[T0]]"
        origin:
          op: fee7bbfada6341479700f33335f75e71
          stage: defined
        lease: null
        next-child:
          F: 2
        transitions:
          - from: backlog
            to: in-review
            role: dev
            actor: us018-dev
            at: 2026-10-04T00:26:53.1538171Z
            op: 177699f2009b428196f59a68c0f36a2e
          - from: in-review
            to: done
            role: code-reviewer
            actor: us018-code-reviewer
            at: 2026-10-04T00:28:44.5286059Z
            op: 2948cebd786f46dda16d0a42ef22ef32
            cause: S1
        assignee: code-reviewer
        activities:
          - kind: review-pass
            outcome: clean
            actor: us018-code-reviewer
            at: 2026-10-04T00:28:44.5286059Z
        ---
        # T1

        body text
        """;

    // A story whose Acceptance Criteria hold prose before the list and bullets without minted ids (AGENTWF-US-001, AGENTWF-US-006).
    public const string ProseStory = """
        ---
        id: S1
        title: Build the server
        state: cancelled
        type: story
        transitions:
          - from: architected
            to: cancelled
            role: human
            actor: orch-human-human
            at: 2026-10-04T06:16:56.8140495Z
            op: d443849bb9e2419c88c43c844fd8a50a
        ---

        # S1

        ## Acceptance Criteria

        (carried over from WI-075, unchanged in substance — repo/namespace-specific
        criteria updated below)

        - Given the MCP server is running, when a client calls a read-only query
          tool, then it returns matching work items.
        - AC7: kept as written
        - Sample 10: not a minted id

        ## Notes

        kept
        """;

    // The story with a valid list already.
    public const string CurrentTask = """
        ---
        state: done
        title: current
        type: task
        parent: "[[S1]]"
        origin-op: "0d26c9168e1f418d8b8e77b8b4867fb1:C1"
        log:
        - action: "task:backlog/claimed"
          from: backlog
          to: done
          actor: dev
          at: 1795853268023
          counted: true
        ---
        body
        """;

    // Frontmatter YAML the parser refuses.
    public const string Unconvertible = """
        ---
        type: task
        state: done
        title: "a multi-line
        quoted scalar with bad
          indentation"
        transitions:
          - from: a
        ---
        body
        """;

    public const string NotAnItem = """
        ---
        aw-create-nonce: 7a6962dfc962442cb83acb6fe897aa5f
        next-root:
          AGENTWF-US-: 185
        ---
        """;
}
