# Workflow viewer

The workflow viewer is a static web page that shows a [workflow export](workflow-export.md): one tab per item type, a diagram of its states and moves, and a panel with the details of the selected state. It is the folder `viewer/` in the repository. It needs no build step, no server and no network access except the address you ask it to load.

## Export a workflow

```sh
aw export-workflow --file samples/kanban.workflow.yaml --out kanban.json
```

`--out` names the file to write. Without it the file is written beside the input with a `.json` extension. See [workflow export](workflow-export.md) for the full command and the format.

## Open the viewer

Open `viewer/index.html` in a browser straight from disk, or serve the `viewer/` folder from any static web host. A copy of the folder works anywhere; the files do not depend on their location.

## Load a workflow

Three ways load an export. Each one replaces the view as a whole.

- **Pick a file.** Select `Open file` and choose the exported `.json` file.
- **Drop a file.** Drag the file onto the page.
- **Enter an address.** Type the address of an export in the address box and select `Load`, or press Enter.

The viewer can also load an address given in its own web address, with the `url` parameter:

```text
viewer/index.html?url=https://example.org/kanban.json
viewer/index.html?url=../workflows/kanban.json
```

An absolute address must start with `http:` or `https:`. A relative address is resolved against the address of the viewer page, so `?url=../workflows/kanban.json` on `https://user.github.io/AgentWorkflow/viewer/` loads `https://user.github.io/AgentWorkflow/workflows/kanban.json`. A relative address needs a page served over `http:` or `https:`; a page opened from disk has no such base, so use an absolute address there.

The host of the export must allow cross-origin reads (CORS), because the viewer fetches the file from the browser. `raw.githubusercontent.com` and GitHub Pages do. A host that does not allow it gives the message `the address could not be fetched (offline, or the site does not allow cross-origin reads).`

A page served over https cannot load an http address: the browser blocks it as mixed content and the viewer shows the could-not-be-fetched message. Use an `https:` address from an `https:` page.

## What the view shows

- The workflow id and its roles.
- A tab for each item type, with the type's description under the tabs when the workflow has one.
- A diagram with one box for each state of the selected type, from the initial state downward. The initial state is marked and a terminal state has a double border. Arrows join states; an arrow to a later state runs down the right side and an arrow to the same or an earlier state runs down the left. Moves between the same two states share one arrow, labelled with every trigger.
- A panel for the selected state. Select a box or an arrow label to choose the state. For each move the panel shows the trigger, where it goes (`stays` when it has no target, or the state it came from for a returning move), the event it runs on, the roles allowed to fire it, its description, its lease, the fields its output takes, the parts it writes and the item types it files. Guards, steps before and after, and steps of the change are listed by name only.

All text comes from the export. The viewer shows it as plain text and never as HTML.

## Share a view

Selecting a type or a state updates the viewer's own web address, for example:

```text
viewer/index.html?url=https://example.org/kanban.json&type=card&state=doing
```

`Copy link` copies that address. Opened in another browser window it loads the same workflow with the same type and state selected. A `type` or `state` that the workflow does not have is not an error. An unknown `type` shows the first type with its initial state, and the notice names the type; a `state` given with it is not applied, and the notice says so. An unknown `state` for a known type shows that type's initial state, and the notice names the state.

A picked or dropped file has no web address. The address loses its `url` parameter and `Copy link` is disabled. The viewer shows: `A picked file has no web address to share. Host the file and load it by address to share the view.`

## Open shared links with care

Opening a link that holds `?url=` makes your browser fetch the address chosen by whoever shared the link. Open links only from people you trust. The viewer sends no cookies and no referrer, makes one request with no retry, and stops at 5 MB. The fetched text is shown as text only.

## Framing

Other sites can embed the viewer page in a frame. This is accepted. GitHub Pages, which hosts the page, cannot send a header that forbids framing, and a policy set inside the page cannot forbid it either: the frame-ancestors directive is ignored in a content security policy set by a meta tag. The page holds no secrets and no action that changes anything, so a framed copy exposes nothing a direct visit does not.

## When a load fails

A failed load never leaves a half-shown workflow. The previous view is cleared and the page shows `Could not load <file name or address>: <problem>`. The viewer never shows a local file path, only the file name.

| Problem | Meaning |
|---|---|
| `only http and https addresses can be loaded.` | The address uses another scheme, such as `ftp:`, `data:`, `file:` or `javascript:`. |
| `the address could not be fetched (offline, or the site does not allow cross-origin reads).` | The request failed: no network, the host does not allow cross-origin reads, or an http address was requested from an https page. |
| `the server answered <status> <text>.` | The server answered outside 200 to 299, for example `the server answered 404 Not Found.` When the server sends no status text the message is `the server answered 404.` |
| `larger than 5 MB.` | The file or the response is over 5 MB, counted in bytes: the limit is 5,242,880 bytes. When the server declares a size over the limit, the body is not read. Otherwise reading stops once the limit is passed. A picked file is checked by its size. |
| `the content could not be read.` | The browser could not read the file or the response body. |
| `not JSON: <parser message>.` | The text is not JSON. |
| `not a workflow export: format must be agentworkflow.workflow-export.` | The `format` key is missing or has another value. |
| `not a workflow export: formatVersion must be the number 1.` | The `formatVersion` key is missing or is not a number, for example the text `"1"`. |
| `export format version 2 is not supported (this viewer reads 1).` | The `formatVersion` is a number other than `1`. |
| `<json path>: <problem>` | The shape is wrong. The path names the first problem, for example `types[0].states[1].moves[0].roles: expected a list of names.` When there are more, the message ends with a count, such as `(2 more problems)`. |
| `types[0].initial: state dne is not in type card.` | An `initial` or a move `to` names a state its type does not have. The same message form covers a move: `types[0].states[0].moves[0].to: state dne is not in type card.` |
| `too many states: <n> (this viewer shows at most 1000).` | The export holds more than 1,000 states, counted across all types. Nothing is drawn. `<n>` is the count, for example `1001`. |
| `types: no item types to show.` | The export holds `types: []`. The format allows an empty list, but the viewer has nothing to draw. |

The viewer ignores keys it does not know, so a newer export with extra keys still loads.
