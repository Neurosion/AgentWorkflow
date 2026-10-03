namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

internal static class Notes
{
    public const string Full = """
        ---
        type: task
        parent: "[[AW-US-1]]"
        status: in-review
        title: Build the reader
        lease:
          owner: dev-1
          expires: 2026-09-26T12:00:00Z
        priority: 2
        scope:
          - src/Reading/**
          - tests/Reading/**
        origin:
          op: op-1
          stage: architecting
        depends-on:
          - "[[AW-US-1-T1]]"
        blocks: ["[[AW-US-1-T3]]"]
        activities:
          - kind: review-pass
            outcome: findings
            note: two issues
            actor: reviewer-1
            at: 2026-09-26T10:00:00Z
            ref: AW-US-9-D1
            resolved-at: 2026-09-26T11:00:00Z
            findings:
              - title: Naming
                text: Rename it.
        transitions:
          - from: backlog
            to: in-progress
            role: dev
            actor: dev-1
            at: 2026-09-26T09:00:00Z
          - from: in-progress
            to: in-review
            role: dev
            actor: dev-1
            at: 2026-09-26T09:30:00Z
            op: op-2
        decisions:
          - question: Which store?
            options: [obsidian, github]
            asked-by: dev-1
            asked-at: 2026-09-26T09:10:00Z
            answer: obsidian
            answered-by: james
            answered-at: 2026-09-26T09:20:00Z
        tags:
          - mcp
        ---

        # AW-US-1-T2 - Build the reader

        ## Description

        Read notes. See [[AW-US-9]].

        ### Detail

        Nested.

        ## Plan

        Step one.
        """;

    public static string With(string frontmatterLines, string body = "") => $"---\n{frontmatterLines}\n---\n{body}";

    public static string Typed(string type, string status, string extra = "", string body = "") =>
        With($"type: {type}\nstatus: {status}\ntitle: {type} {status}\n{extra}".TrimEnd(), body);
}
