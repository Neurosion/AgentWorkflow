# Overview

New here? Skip straight to [quickstart](quickstart.md). Engineers:
[user guide](user-guide.md).

## The problem

AI agents write code, review it, check security. Unsupervised, an agent can
skip steps, mark its own work done without review, or edit something outside
its assignment. This system enforces the rules: a step only happens if the
rulebook allows it.

## The board

A kanban board. Cards move through columns as work finishes. A card is a
piece of work — story, task, code review. A column is a state — not started,
being built, under review, done.

Cards are notes in Obsidian, plain text, readable by anyone. The rulebook is
a YAML file: for each card type, which columns exist and which moves are
legal.

## Moves are checked

An agent can't just declare a card done. Every move gets checked:

- Right role for this move — a developer can't approve their own review.
- Required output actually produced — no leaving planning without a
  description.
- Dependencies finished — a story can't reach done with an open task.

Any check fails, nothing moves. Agent gets every reason at once.

## One story's path

Sample rulebook (`samples/kanban.basic.workflow.yaml`):

1. **Backlog** — business analyst writes description, use cases, acceptance
   criteria. → **Defined**.
2. **Defined** — architect adds technical plan, creates task and review
   cards. → **Architected**.
3. **Architected** — QA writes test plan. → **Test Planned**.
4. **Test Planned** — developer starts. → **In Progress**.
5. **In Progress** — developers claim and finish tasks, each reviewed. Once
   all tasks and reviews finish, story advances itself. → **In Review**.
6. **In Review** — human approves. → **Done**.

Defined can't skip straight to Done — that move doesn't exist in the
rulebook.

```mermaid
stateDiagram-v2
    [*] --> Backlog
    Backlog --> Defined: business analyst writes it up
    Defined --> Architected: architect plans + creates tasks
    Architected --> TestPlanned: QA writes test plan
    TestPlanned --> InProgress: developer starts
    InProgress --> InReview: all tasks + reviews done (automatic)
    InReview --> Done: human approves
    Done --> [*]
```

## When something's wrong

- **Reviewer finds a problem** — card goes back a column, problem recorded
  as its own card, fixed and closed before the story finishes.
- **Agent needs a human call** — the agent files the question as a decision
  card and the asking card waits; a human answers the decision card and the
  asking card resumes where it was.
- **Something's off but not blocking** — agent raises a flag, visible to
  humans, work continues.

```mermaid
flowchart LR
    A[Agent tries a move] --> B{Rulebook checks it}
    B -->|allowed| C[Card moves, work continues]
    B -->|missing output| D[Refused, agent told why]
    B -->|needs a human call| E[Card waits on a decision card]
    B -->|reviewer found a problem| F[Card goes back a column\n+ finding recorded]
    B -->|not blocking| G[Flag raised, work continues]
```

## What humans do

- Read any card as a note in Obsidian.
- Check the whole board, or one card's full state and history, on demand.
- Approve final done, answer decision cards, resolve flags, cancel or
  reassign by hand. Everything else runs through agents and the rulebook.

## Where to go next

- Change what counts as done, add a card type, add an approval step: [user guide](user-guide.md).
- First-time setup: [user guide § Setup](user-guide.md#setup).
- Briefing an agent: [agent instructions](agent-instructions.md).
