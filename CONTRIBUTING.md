# Contributing

Build, change and submit work on AgentWorkflow.

Code rules: [CLAUDE.md](CLAUDE.md). Setup, build and test (warnings are errors): [dev-setup.md](docs/dev-setup.md#development-setup).

## Work items

Every change belongs to a work item (a story, a task) with an id like `PROJ-050` or `PROJ-050-T6`. No id yet: file the work item first.

No access to the work-item store (outside contributors)? Open an issue or a pull request without an id. A maintainer files the work item and adds its id to the commits.

## Branches

- Branch off `main`. Name it `<type>/<work-item-id>-<slug>`, for example `feat/PROJ-050-docs`.
- Agents on the sample workflow use the claim's worktree and `task/<task-id>` branch instead: [docs/agents/shell-and-scope.md](docs/agents/shell-and-scope.md).
- This repo's own agent rules (caveman style, Serena navigation, scratch): [.agents/repo-style.md](.agents/repo-style.md). The shipped guides in `docs/agents/` do not hold them.

## Commits

- Subject: `<type>(<work-item-id>): <outcome>`. The outcome is the business or functional goal.
  - Good: `fix(PROJ-044-T1): agents can add tasks from PowerShell 5.1`
  - Bad: `fix(PROJ-044-T1): Add-Task.ps1 PS 5.1 parse fix`
- `<type>` is a Conventional Commits type: `feat`, `fix`, `docs`, `test`, `refactor`, `chore`.
- Body, when needed: root cause, non-obvious decisions, constraints, rejected alternatives. Keep it short.
- Run `dotnet build` and `dotnet test` before each commit.

## Pull requests

- Open the pull request against `main`. Put the work item id in the title.
- CI ([releasing.md](docs/releasing.md)) builds and runs the tests on every pull request. It must pass before merge.
- Changed docs under `docs/`? Run `dotnet pack` so the plugin's copy in `samples/claude-code/plugin/docs/` stays in sync ([releasing.md](docs/releasing.md#releasing-the-plugin)).

## Layer rules

Project references: [architecture.md](docs/architecture.md#architecture).

- Fitness tests in `tests/AgentWorkflow.Tests/Architecture/` fail `dotnet test` when a change breaks a layer rule. The table in [architecture.md](docs/architecture.md#fitness-tests) names the main checks; the folder holds the full set.
- Other code rules (process as data, store writes, `Outcome<T>`, command allowlist, test stack): [CLAUDE.md](CLAUDE.md#rules).

## Where docs live

| Page | Covers |
|---|---|
| [README.md](README.md) | What AgentWorkflow is, install, first run |
| [docs/user-guide.md](docs/user-guide.md) | Running a workflow day to day |
| [docs/glossary.md](docs/glossary.md) | One word per idea; use these terms in docs |
| [docs/dev-setup.md](docs/dev-setup.md) | Build, test, run from source, local pack |
| [docs/architecture.md](docs/architecture.md) | Layers, fitness tests, key flows, note layout, conventions |
| [docs/extending.md](docs/extending.md) | Add a tool, guard, store, command, definition field, AI tool profile |
| [docs/releasing.md](docs/releasing.md) | CI, releases, plugin docs sync |
