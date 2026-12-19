# Dogfood build workflow

This repo can run its own build work through AgentWorkflow.

| File | Holds |
|---|---|
| [`samples/agentworkflow-build.workflow.yaml`](../samples/agentworkflow-build.workflow.yaml) | The workflow |
| [`samples/run/build.env.example`](../samples/run/build.env.example) | Launcher settings |
| [`samples/run/builder.prompt.md`](../samples/run/builder.prompt.md) | Builder prompt |
| [`samples/run/reviewer.prompt.md`](../samples/run/reviewer.prompt.md) | Reviewer prompt |

## How work flows

A human files a story (description, acceptance criteria, optionally the stories it depends on), then splits it into slices of one small outcome each. The slice type is its model tier. `run` maps each role to an agent, so the tier picks the model; model names appear only in each agent's arguments in the env file.

| Slice type | Claimed by role | Example model |
|---|---|---|
| `slice-low` | `mechanical` | Haiku |
| `slice-mid` | `designer` | Sonnet |
| `slice-high` | `architect` | Opus |

```mermaid
flowchart LR
    S["story: human splits into slices"] --> B["building: slices claimed by tier"]
    B -- "all slices done" --> R["in-review: reviewer checks the story branch"]
    R -- "approve" --> L["ready-to-land"]
    R -- "changes-requested: fix slices" --> B
    L -- "human: landed" --> D["merged, pack-local"]
    L -- "human: fix slices" --> B
```

### Worktree

- Splitting opens the story worktree `agents/worktrees/<story>` on branch `task/<story>`. Every slice of the story works there.
- A slice is done when its builder submits a commit and `dotnet test` passes in the story worktree. The server runs the tests itself and refuses the submit if they fail.
- When every slice is done, the story moves to `in-review`.

### Review and landing

- The `reviewer` agent checks the story branch against the story's criteria. It approves (the story moves to `ready-to-land`) or requests changes by filing fix slices (the story returns to `building`).
- Only a human lands a story. The `landed` move:
  1. `before`: merges the story branch. A failed merge refuses the move and keeps the worktree.
  2. `after` the commit: removes the worktree and runs the `pack-local` catalog command (`scripts/pack-local.ps1` in the repo root), so the local feed carries the merged build.
- A failed worktree removal, branch deletion or pack is reported as `unfired`. The merge stands, and a failed step does not skip the steps after it.
- The `landed` call returns only after the pack finishes.

### What a builder sees

Only its slice: the criteria plus the `target`, `pattern`, `check` and `notes` parts, delivered through `get_context` and the prompt's `{context}`. It never reads the wider notes or design documents of the project.

## Splitting a story into slices

Each slice:

- has one outcome, stated in a one-line title;
- has one to four criteria that only this slice must meet;
- names the files or symbols to change in `Target`, and the command that proves the change in `Check`;
- names existing code to copy in `Pattern`, when there is some;
- is written tersely, so the brief stays small.

Pick the tier:

| Tier | Use when | `Notes` |
|---|---|---|
| `slice-low` (mechanical) | Target file known, a pattern to copy, a clear pass or fail check. No design choice left | Empty |
| `slice-mid` (designer) | A small design choice: a name, a type shape, where code belongs | The hints it needs |
| `slice-high` (architect) | A design choice that spans several parts of the code. Use rarely; keep the slice short and focused | As needed |

A slice that needs more judgment than its tier allows: the builder uses the `ask` move, which files a decision for a human, instead of guessing.

## Ordering

| Between | How |
|---|---|
| Stories | List the stories it needs under the top-level `depends-on` field at create. No slice of the story can be claimed until every story it depends on is done |
| Slices of one story | A slice entry lists `depends-on` siblings: `<story id>.<key>` of an entry in the same submit, or an existing slice id. The engine writes them as `depends-on` links |

- The launcher's dry run shows blocked slices as skipped with `link-unsatisfied`.
- A `depends-on` target that is not a child of the story is refused when the slices are filed.
- Slices share one worktree, so keep `Run__MaxConcurrent=1`.

## Register the stories

Pick the store first. Dry run verified: create, slice, claim, test gate, review, land.

| Store | Notes |
|---|---|
| File (`Store__Kind=file`, the example's default) | No extra setup or cost |
| Obsidian (`Store__Kind=obsidian`) | Obsidian app running; much slower (one CLI process per store call, several minutes for the dry run) |

Obsidian settings:

- `Store__Obsidian__Folder` and `Engine__PlanLogPath` (no default plan log).
- `Store__Obsidian__Vault`: the vault name, passed as `vault=<name>` on every CLI call. Unset, the CLI uses its active vault.

A fresh store numbers its stories from `PROJ-001`, so the engine's ids do not match the ids of any other tracker. Put an id from another tracker in each story's title or description.

Prerequisites: `aw` on your `PATH` ([install it](dev-setup.md#install-aw-from-the-feed)) and `openssl` (on Windows it ships with Git Bash; run the `openssl` commands there). Each `aw` command prompts for the key passphrase. For headless runs set `Session__Passphrase__From` to `env` or `file` ([configuration](configuration.md)).

1. Copy `samples/run/build.env.example` to `.agentworkflow/build.env`. Replace `<repo>` and `<home>` with absolute paths. The file store folder must exist:

   ```sh
   mkdir -p <repo>/.agentworkflow/build-items
   ```

2. Make the signing key pair at the two `Session__*KeyPath` paths. The launcher loads only a passphrase-encrypted P-256 key. `openssl genpkey` prompts for a passphrase; remember it, every `aw` command asks for it. Each tool verb signs its own token from the private key, so no token is minted.

   ```sh
   mkdir -p <home>/.agentworkflow/keys
   openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -aes-256-cbc -out <home>/.agentworkflow/keys/agentworkflow-build.private.pem
   openssl pkey -in <home>/.agentworkflow/keys/agentworkflow-build.private.pem -pubout -out <home>/.agentworkflow/keys/agentworkflow-build.public.pem
   chmod 600 <home>/.agentworkflow/keys/agentworkflow-build.private.pem
   ```

   `chmod 600` applies on Linux and macOS. `openssl pkey` prompts for the passphrase too.
3. Create each story. Write the output JSON to a file and pass it with `@`. The tool verbs default to the `default` workflow, so name `build`:

   ```sh
   aw create --type story --Identity:Role human --Identity:Workflow build --output @story.json --env-file .agentworkflow/build.env
   ```

   ```json
   {
     "title": "...",
     "description": "...",
     "criteria": ["..."]
   }
   ```

   - A chained story adds `depends-on` with the id of the story it needs. Create each story after the one it names. Format: [`samples/schemas/build-create.json`](../samples/schemas/build-create.json), which refuses any other field.

   ```json
   {
     "title": "...",
     "description": "...",
     "criteria": ["..."],
     "depends-on": ["PROJ-001"]
   }
   ```

4. Split each story you want built. The format is [`samples/schemas/build-slices.json`](../samples/schemas/build-slices.json). Example `slices.json`:

   ```json
   {
     "items": [
       {
         "type": "slice-low",
         "key": "first",
         "title": "...",
         "criteria": ["..."],
         "target": "src/Example.cs",
         "check": "dotnet test --filter-class *ExampleTests"
       }
     ]
   }
   ```

   ```sh
   aw submit <story> --Identity:Role human --Identity:Workflow build --trigger sliced --output @slices.json --env-file .agentworkflow/build.env
   ```

## Start the run

1. Check what would start. Nothing is claimed; the output lists each ready slice with the role and agent that would take it.

   ```sh
   aw run --workflow build --env-file .agentworkflow/build.env --dry-run
   ```

2. Start it: the same command without `--dry-run`. To stop, create the `Run__Stop__File` file or press Ctrl+C.
3. When a story reaches `ready-to-land`, look over the branch. Submit `landed` (empty output) or `changes-requested` (with fix slices).
